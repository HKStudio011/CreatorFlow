using System.Collections.Concurrent;
using CreatorFlow.Core.ExternalMcp;
using ModelContextProtocol.Client;

namespace CreatorFlow.Core.Mcp;

/// <summary>Caches current MCP sessions and produces connection-only or discovery results.</summary>
public sealed class McpConnectionManager : IAsyncDisposable
{
    private const int MaximumDiscoveredTools = 128;
    private readonly McpConfigurationStore _store;
    private readonly IMcpClientSessionFactory _factory;
    private readonly ConcurrentDictionary<string, ConnectionState> _states = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, McpConnectionHealth> _health = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Task, byte> _lateConnectCleanups = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationTokenSource _processExit = new();
    private readonly object _disposeSync = new();
    private Task? _disposeTask;
    private int _disposed;

    /// <summary>Creates a manager backed by official SDK sessions.</summary>
    public McpConnectionManager(McpConfigurationStore store)
        : this(store, new SdkMcpClientSessionFactory()) { }

    internal McpConnectionManager(McpConfigurationStore store, IMcpClientSessionFactory factory)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(factory);
        _store = store;
        _factory = factory;
        foreach (var server in _store.List())
            SetHealth(server.Id, server.Enabled ? McpConnectionHealthStatus.Unknown : McpConnectionHealthStatus.Disabled);
    }

    /// <summary>Returns the last observed runtime health without inferring it from configured permissions.</summary>
    public McpConnectionHealth GetHealth(string serverId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        if (_health.TryGetValue(serverId, out var health)) return health;
        var status = McpConnectionHealthStatus.Unknown;
        if (_disposed != 0)
        {
            status = McpConnectionHealthStatus.Disabled;
        }
        else
        {
            try
            {
                status = _store.GetRequired(serverId).Enabled
                    ? McpConnectionHealthStatus.Unknown
                    : McpConnectionHealthStatus.Disabled;
            }
            catch (KeyNotFoundException)
            {
            }
        }

        return _health.GetOrAdd(serverId, new McpConnectionHealth(
            serverId,
            status,
            LastError: null,
            DateTimeOffset.UtcNow));
    }

    /// <summary>Checks connectivity and tool listing without exposing discovered tools.</summary>
    public async Task<McpDiscoveryResult> TestConnectionAsync(string serverId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        try
        {
            var server = _store.GetRequired(serverId);
            _ = await ConnectAndListAsync(server, cancellationToken).ConfigureAwait(false);
            return new McpDiscoveryResult { ServerId = serverId };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SetHealth(serverId, McpConnectionHealthStatus.Unknown);
            throw;
        }
        catch (Exception error)
        {
            SetHealthError(serverId, error);
            return Failure(serverId, error);
        }
    }

    /// <summary>Discovers and validates tools for an enabled server.</summary>
    public async Task<McpDiscoveryResult> DiscoverAsync(string serverId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        try
        {
            var server = _store.GetRequired(serverId);
            if (!server.Enabled)
            {
                SetHealth(serverId, McpConnectionHealthStatus.Disabled);
                return new McpDiscoveryResult
                {
                    ServerId = serverId,
                    Error = $"MCP server '{serverId}' is disabled.",
                };
            }

            var connection = await ConnectAndListAsync(server, cancellationToken).ConfigureAwait(false);
            var descriptors = CreateDescriptors(server, connection.Tools);
            var byOriginalName = descriptors.ToDictionary(
                descriptor => descriptor.OriginalName, StringComparer.Ordinal);
            return new McpDiscoveryResult
            {
                ServerId = serverId,
                Tools = descriptors,
                ExternalTools = connection.Tools.Select(tool => new McpExternalToolDescriptor(
                        byOriginalName[tool.ProtocolTool.Name], ExternalMcpToolPolicy.Classify(tool)))
                    .OrderBy(tool => tool.Tool.ExposedId, StringComparer.Ordinal)
                    .ToArray(),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SetHealth(serverId, McpConnectionHealthStatus.Unknown);
            throw;
        }
        catch (Exception error)
        {
            SetHealthError(serverId, error);
            return Failure(serverId, error);
        }
    }

    /// <summary>Disposes cached states whose server was removed, disabled, or had connection configuration changed.</summary>
    public async Task ReloadAsync(CancellationToken cancellationToken)
    {
        if (_disposed != 0)
        {
            await DisposeAsync().ConfigureAwait(false);
            return;
        }

        var serverIds = _states.Keys.Concat(_health.Keys)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        foreach (var serverId in serverIds)
            await ReloadServerAsync(serverId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Disconnects one cached server if present and invalidates snapshots bound to its state.</summary>
    public async Task DisconnectAsync(string serverId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        if (_disposed != 0)
        {
            await DisposeAsync().ConfigureAwait(false);
            return;
        }

        await DisconnectCoreAsync(serverId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        Cancel(_shutdown);
        lock (_disposeSync)
        {
            MarkDisposed();
            _disposeTask ??= DisposeAllAsync();
            return new ValueTask(_disposeTask);
        }
    }

    /// <summary>Invalidates invocations and synchronously kills owned stdio trees before process-exit waiting.</summary>
    internal void AbortAtProcessExit() => AbortAtProcessExit(TimeSpan.FromSeconds(5));

    internal void AbortAtProcessExit(TimeSpan timeout)
    {
        Interlocked.Exchange(ref _disposed, 1);
        CancelAtProcessExit(_processExit);
        CancelAtProcessExit(_shutdown);
        lock (_disposeSync) MarkDisposed();
        if (_factory is IMcpProcessExitCleanup cleanup) cleanup.AbortOwnedProcesses(timeout);
    }

    private static void CancelAtProcessExit(CancellationTokenSource source) =>
        _ = CancelAtProcessExitAsync(source);

    private static async Task CancelAtProcessExitAsync(CancellationTokenSource source)
    {
        try
        {
            await source.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
            // Cancellation failures remain observed without delaying hard process cleanup.
        }
    }

    private static void Cancel(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Repeated host shutdown is idempotent.
        }
    }

    private void MarkDisposed()
    {
        foreach (var serverId in _health.Keys.Concat(_states.Keys).Distinct(StringComparer.Ordinal))
            SetHealth(serverId, McpConnectionHealthStatus.Disabled);
    }

    internal async Task<(ConnectionState State, IReadOnlyList<McpClientTool> Tools)> ListToolsForPolicyAsync(
        McpServerDefinition server,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        try
        {
            return await ConnectAndListAsync(server, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SetHealth(server.Id, McpConnectionHealthStatus.Unknown);
            throw;
        }
        catch (Exception error)
        {
            SetHealthError(server.Id, error);
            throw;
        }
    }

    internal bool IsInvocationAllowed(ConnectionState state, string exposedToolId)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(exposedToolId);
        if (_disposed != 0 ||
            !_states.TryGetValue(state.Server.Id, out var currentState) ||
            !ReferenceEquals(state, currentState))
            return false;

        try
        {
            var current = _store.GetRequired(state.Server.Id);
            return current.Enabled &&
                SameConnectionIdentity(state.Server, current) &&
                current.EnabledTools.Contains(exposedToolId, StringComparer.Ordinal);
        }
        catch (KeyNotFoundException)
        {
            return false;
        }
    }

    internal static IReadOnlyList<McpToolDescriptor> CreateDescriptors(
        McpServerDefinition server,
        IReadOnlyList<McpClientTool> tools)
    {
        if (tools.Count > MaximumDiscoveredTools)
            throw new InvalidDataException(
                $"MCP server '{server.Id}' returned more than {MaximumDiscoveredTools} tools (128 maximum).");

        var originalNames = new HashSet<string>(StringComparer.Ordinal);
        var enabledTools = new HashSet<string>(server.EnabledTools, StringComparer.Ordinal);
        var descriptors = new List<McpToolDescriptor>(tools.Count);
        foreach (var tool in tools)
        {
            if (tool is null) throw new InvalidDataException($"MCP server '{server.Id}' returned a null tool.");
            var originalName = tool.ProtocolTool.Name;
            if (!originalNames.Add(originalName))
                throw new InvalidDataException(
                    $"MCP server '{server.Id}' returned duplicate tool name '{originalName}'.");

            var exposedId = McpToolNaming.Create(server.Id, originalName);
            descriptors.Add(new McpToolDescriptor
            {
                ServerId = server.Id,
                OriginalName = originalName,
                ExposedId = exposedId,
                Description = tool.Description,
                Enabled = enabledTools.Contains(exposedId),
            });
        }

        return descriptors.OrderBy(tool => tool.ExposedId, StringComparer.Ordinal).ToArray();
    }

    private async Task<(ConnectionState State, IReadOnlyList<McpClientTool> Tools)> ConnectAndListAsync(
        McpServerDefinition server,
        CancellationToken cancellationToken)
    {
        SetHealth(server.Id, McpConnectionHealthStatus.Connecting);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        var gate = _gates.GetOrAdd(server.Id, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(operation.Token).ConfigureAwait(false);
        ConnectionState? state = null;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_states.TryGetValue(server.Id, out var existing))
            {
                if (SameConnectionIdentity(existing.Server, server))
                {
                    state = existing;
                }
                else
                {
                    _states.TryRemove(server.Id, out _);
                    await DisposeStateQuietlyAsync(existing).ConfigureAwait(false);
                }
            }

            if (state is null)
            {
                state = new ConnectionState(server);
                _states[server.Id] = state;
            }

            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(server.ConnectTimeoutSeconds));
            try
            {
                state.Session ??= await ConnectAsync(state.Server, timeout.Token).ConfigureAwait(false);
                var tools = await state.Session.ListToolsAsync(timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
                SetHealth(server.Id, McpConnectionHealthStatus.Connected);
                return (state, tools);
            }
            catch (OperationCanceledException error) when (
                !operation.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"MCP server '{server.Id}' did not connect and list tools within {server.ConnectTimeoutSeconds} seconds.",
                    error);
            }
        }
        catch
        {
            if (state is not null)
            {
                if (_states.TryGetValue(server.Id, out var current) && ReferenceEquals(state, current))
                    _states.TryRemove(server.Id, out _);
                await DisposeStateQuietlyAsync(state).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<IMcpClientSession> ConnectAsync(
        McpServerDefinition server,
        CancellationToken cancellationToken)
    {
        var pending = _factory.ConnectAsync(server, cancellationToken);
        try
        {
            return await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TrackLateConnectCleanup(pending);
            throw;
        }
    }

    private async Task DisposeAllAsync()
    {
        var serverIds = _gates.Keys.Order(StringComparer.Ordinal).ToArray();
        await Task.WhenAll(serverIds.Select(serverId => DisconnectCoreAsync(
                serverId,
                CancellationToken.None,
                shutdownCleanup: true)))
            .ConfigureAwait(false);
        await WaitForLateConnectCleanupsAsync().ConfigureAwait(false);
    }

    private async Task ReloadServerAsync(string serverId, CancellationToken cancellationToken)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        var gate = _gates.GetOrAdd(serverId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(operation.Token).ConfigureAwait(false);
        try
        {
            if (_disposed != 0)
            {
                SetHealth(serverId, McpConnectionHealthStatus.Disabled);
                return;
            }

            _states.TryGetValue(serverId, out var state);
            McpServerDefinition? current;
            try
            {
                current = _store.GetRequired(serverId);
            }
            catch (KeyNotFoundException)
            {
                current = null;
            }

            if (current is null)
            {
                if (state is not null)
                {
                    _states.TryRemove(serverId, out _);
                    await DisposeStateQuietlyAsync(state).ConfigureAwait(false);
                }
                _health.TryRemove(serverId, out _);
                return;
            }

            if (!current.Enabled)
            {
                if (state is not null)
                {
                    _states.TryRemove(serverId, out _);
                    await DisposeStateQuietlyAsync(state).ConfigureAwait(false);
                }
                SetHealth(serverId, McpConnectionHealthStatus.Disabled);
                return;
            }

            if (state is null)
            {
                SetHealth(serverId, McpConnectionHealthStatus.Unknown);
                return;
            }

            if (SameConnectionIdentity(state.Server, current)) return;
            _states.TryRemove(serverId, out _);
            await DisposeStateQuietlyAsync(state).ConfigureAwait(false);
            SetHealth(serverId, McpConnectionHealthStatus.Unknown);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task DisconnectCoreAsync(
        string serverId,
        CancellationToken cancellationToken,
        bool shutdownCleanup = false)
    {
        if (shutdownCleanup && _processExit.IsCancellationRequested)
        {
            MarkDisconnected(serverId);
            return;
        }

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            shutdownCleanup ? _processExit.Token : _shutdown.Token);
        var gate = _gates.GetOrAdd(serverId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(operation.Token).ConfigureAwait(false);
        try
        {
            if (_states.TryRemove(serverId, out var state))
                await DisposeStateQuietlyAsync(state).ConfigureAwait(false);
            MarkDisconnected(serverId);
        }
        finally
        {
            gate.Release();
        }
    }

    private void MarkDisconnected(string serverId)
    {
        if (_disposed != 0)
        {
            SetHealth(serverId, McpConnectionHealthStatus.Disabled);
            return;
        }

        try
        {
            SetHealth(
                serverId,
                _store.GetRequired(serverId).Enabled
                    ? McpConnectionHealthStatus.Unknown
                    : McpConnectionHealthStatus.Disabled);
        }
        catch (KeyNotFoundException)
        {
            _health.TryRemove(serverId, out _);
        }
    }

    private void TrackLateConnectCleanup(Task<IMcpClientSession> pending)
    {
        var cleanup = DisposeLateSessionAsync(pending);
        _lateConnectCleanups[cleanup] = 0;
        _ = cleanup.ContinueWith(
            static (task, state) =>
            {
                var cleanups = (ConcurrentDictionary<Task, byte>)state!;
                cleanups.TryRemove(task, out _);
                _ = task.Exception;
            },
            _lateConnectCleanups,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task WaitForLateConnectCleanupsAsync()
    {
        while (!_processExit.IsCancellationRequested)
        {
            var cleanups = _lateConnectCleanups.Keys.ToArray();
            if (cleanups.Length == 0) return;
            using var deadline = new CancellationTokenSource(
                TimeSpan.FromSeconds(SdkMcpClientSessionFactory.ShutdownTimeoutSeconds));
            try
            {
                await Task.WhenAll(cleanups).WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private static async Task DisposeLateSessionAsync(Task<IMcpClientSession> pending)
    {
        try
        {
            var session = await pending.ConfigureAwait(false);
            await DisposeSessionQuietlyAsync(session).ConfigureAwait(false);
        }
        catch
        {
            // The initiating operation observes the connection error; late cleanup observes it here too.
        }
    }

    private static async Task DisposeStateQuietlyAsync(ConnectionState state)
    {
        var session = state.Session;
        state.Session = null;
        if (session is not null) await DisposeSessionQuietlyAsync(session).ConfigureAwait(false);
    }

    private static async Task DisposeSessionQuietlyAsync(IMcpClientSession session)
    {
        try
        {
            using var deadline = new CancellationTokenSource(
                TimeSpan.FromSeconds(SdkMcpClientSessionFactory.ShutdownTimeoutSeconds));
            await session.DisposeAsync().AsTask().WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch
        {
            // One broken or unresponsive session must not prevent unrelated lifecycle cleanup.
        }
    }

    private static bool SameConnectionIdentity(McpServerDefinition left, McpServerDefinition right) =>
        left.Transport == right.Transport &&
        string.Equals(left.Command, right.Command, StringComparison.Ordinal) &&
        string.Equals(left.WorkingDirectory, right.WorkingDirectory, StringComparison.Ordinal) &&
        string.Equals(left.Url, right.Url, StringComparison.Ordinal) &&
        left.ConnectTimeoutSeconds == right.ConnectTimeoutSeconds &&
        (left.Arguments ?? []).SequenceEqual(right.Arguments ?? [], StringComparer.Ordinal) &&
        SameDictionary(left.Environment, right.Environment, StringComparer.Ordinal) &&
        SameDictionary(left.Headers, right.Headers, StringComparer.OrdinalIgnoreCase);

    private static bool SameDictionary(
        IReadOnlyDictionary<string, string>? left,
        IReadOnlyDictionary<string, string>? right,
        IEqualityComparer<string> keyComparer)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.Count != right.Count) return false;
        foreach (var pair in left)
        {
            var found = false;
            foreach (var candidate in right)
            {
                if (!keyComparer.Equals(pair.Key, candidate.Key)) continue;
                if (!string.Equals(pair.Value, candidate.Value, StringComparison.Ordinal)) return false;
                found = true;
                break;
            }

            if (!found) return false;
        }

        return true;
    }

    private void SetHealth(string serverId, McpConnectionHealthStatus status, string? error = null) =>
        _health[serverId] = new McpConnectionHealth(
            serverId,
            status,
            error,
            DateTimeOffset.UtcNow);

    private void SetHealthError(string serverId, Exception error) =>
        SetHealth(serverId, McpConnectionHealthStatus.Error, Failure(serverId, error).Error);

    private static McpDiscoveryResult Failure(string serverId, Exception error) => new()
    {
        ServerId = serverId,
        Error = $"MCP server '{serverId}' failed: {error.Message}",
    };
}

internal sealed class ConnectionState(McpServerDefinition server)
{
    public McpServerDefinition Server { get; } = server;
    public IMcpClientSession? Session { get; set; }
}
