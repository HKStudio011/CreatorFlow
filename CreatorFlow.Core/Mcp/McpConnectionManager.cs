using System.Collections.Concurrent;
using ModelContextProtocol.Client;

namespace CreatorFlow.Core.Mcp;

/// <summary>Caches MCP sessions and produces connection-only or discovery results.</summary>
public sealed class McpConnectionManager : IAsyncDisposable
{
    private const int MaximumDiscoveredTools = 128;
    private readonly McpConfigurationStore _store;
    private readonly IMcpClientSessionFactory _factory;
    private readonly ConcurrentDictionary<string, SessionState> _states = new(StringComparer.Ordinal);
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
    }

    /// <summary>Checks connectivity and tool listing without exposing discovered tools.</summary>
    public async Task<McpDiscoveryResult> TestConnectionAsync(string serverId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        try
        {
            var server = _store.GetRequired(serverId);
            var session = await GetOrConnectAsync(server, cancellationToken).ConfigureAwait(false);
            _ = await session.ListToolsAsync(cancellationToken).ConfigureAwait(false);
            return new McpDiscoveryResult { ServerId = serverId };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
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
                return new McpDiscoveryResult
                {
                    ServerId = serverId,
                    Error = $"MCP server '{serverId}' is disabled.",
                };

            var session = await GetOrConnectAsync(server, cancellationToken).ConfigureAwait(false);
            var tools = await session.ListToolsAsync(cancellationToken).ConfigureAwait(false);
            return new McpDiscoveryResult
            {
                ServerId = serverId,
                Tools = CreateDescriptors(server, tools),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            return Failure(serverId, error);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var states = _states.Values.ToArray();
        _states.Clear();
        await Task.WhenAll(states.Select(DisposeStateAsync)).ConfigureAwait(false);
    }

    private async Task<IMcpClientSession> GetOrConnectAsync(
        McpServerDefinition server, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var state = _states.GetOrAdd(server.Id, static _ => new SessionState());
        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            return state.Session ??= await _factory.ConnectAsync(server, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    internal async Task<IReadOnlyList<McpClientTool>> ListToolsForPolicyAsync(
        McpServerDefinition server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        var session = await GetOrConnectAsync(server, cancellationToken).ConfigureAwait(false);
        return await session.ListToolsAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static IReadOnlyList<McpToolDescriptor> CreateDescriptors(
        McpServerDefinition server, IReadOnlyList<McpClientTool> tools)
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

    private static async Task DisposeStateAsync(SessionState state)
    {
        await state.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (state.Session is not null) await state.Session.DisposeAsync().ConfigureAwait(false);
            state.Session = null;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private static McpDiscoveryResult Failure(string serverId, Exception error) => new()
    {
        ServerId = serverId,
        Error = $"MCP server '{serverId}' failed: {error.Message}",
    };

    private sealed class SessionState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public IMcpClientSession? Session { get; set; }
    }
}
