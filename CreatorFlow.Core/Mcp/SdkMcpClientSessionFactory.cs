using System.Collections.Concurrent;
using ModelContextProtocol.Client;

namespace CreatorFlow.Core.Mcp;

/// <summary>Creates MCP sessions using official SDK transports.</summary>
public sealed class SdkMcpClientSessionFactory : IMcpClientSessionFactory, IMcpProcessExitCleanup
{
    internal const int ShutdownTimeoutSeconds = 10;
    private readonly Func<IClientTransport, CancellationToken, Task<McpClient>> _createClient;
    private readonly Func<StdioClientTransportOptions, DirectStdioClientTransport> _createStdioTransport;
    private readonly Action<DirectStdioClientTransport>? _stdioTransportTracked;
    private readonly ConcurrentDictionary<DirectStdioClientTransport, byte> _stdioTransports = new();
    private int _processExit;

    /// <summary>Creates a factory using the official SDK client initialization.</summary>
    public SdkMcpClientSessionFactory()
        : this(DefaultCreateClientAsync) { }

    internal SdkMcpClientSessionFactory(Func<IClientTransport, CancellationToken, Task<McpClient>> createClient)
        : this(createClient, null) { }

    internal SdkMcpClientSessionFactory(
        Func<IClientTransport, CancellationToken, Task<McpClient>> createClient,
        Func<StdioClientTransportOptions, DirectStdioClientTransport>? createStdioTransport,
        Action<DirectStdioClientTransport>? stdioTransportTracked = null)
    {
        ArgumentNullException.ThrowIfNull(createClient);
        _createClient = createClient;
        _createStdioTransport = createStdioTransport ?? (options => new DirectStdioClientTransport(options));
        _stdioTransportTracked = stdioTransportTracked;
    }

    /// <inheritdoc />
    public async Task<IMcpClientSession> ConnectAsync(McpServerDefinition server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        IClientTransport transport = server.Transport switch
        {
            McpTransportType.Stdio => _createStdioTransport(CreateStdioOptions(server)),
            McpTransportType.StreamableHttp => new HttpClientTransport(CreateHttpOptions(server)),
            _ => throw new ArgumentException("MCP transport is not supported.", nameof(server)),
        };
        if (transport is DirectStdioClientTransport directStdio) Track(directStdio);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(server.ConnectTimeoutSeconds));
        Task<McpClient>? pending = null;
        try
        {
            pending = _createClient(transport, timeout.Token);
            var client = await pending.WaitAsync(timeout.Token).ConfigureAwait(false);
            return new SdkMcpClientSession(client, transport as IAsyncDisposable);
        }
        catch (Exception error)
        {
            var lateClientCleanup = pending is null ? Task.CompletedTask : DisposeLateClientAsync(pending);
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(ShutdownTimeoutSeconds));
            await DisposeTransportAsync(transport, shutdown.Token).ConfigureAwait(false);
            try
            {
                await lateClientCleanup.WaitAsync(shutdown.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                // The pending client remains observed and receives the same bounded disposal on materialization.
            }

            if (error is OperationCanceledException && !cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
                throw new TimeoutException($"MCP server '{server.Id}' did not connect within {server.ConnectTimeoutSeconds} seconds.", error);
            throw;
        }
    }

    private void Track(DirectStdioClientTransport transport)
    {
        transport.Disposed += OnTransportDisposed;
        _stdioTransports.TryAdd(transport, 0);
        _stdioTransportTracked?.Invoke(transport);
        if (_processExit != 0) transport.Abort();
    }

    private void OnTransportDisposed(DirectStdioClientTransport transport) =>
        _stdioTransports.TryRemove(transport, out _);

    void IMcpProcessExitCleanup.AbortOwnedProcesses() =>
        ((IMcpProcessExitCleanup)this).AbortOwnedProcesses(TimeSpan.FromSeconds(5));

    void IMcpProcessExitCleanup.AbortOwnedProcesses(TimeSpan timeout)
    {
        Interlocked.Exchange(ref _processExit, 1);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var transports = _stdioTransports.Keys.ToArray();
        if (transports.Length == 1)
        {
            AbortOne(transports[0]);
            return;
        }

        Parallel.ForEach(transports, AbortOne);
        return;

        void AbortOne(DirectStdioClientTransport transport)
        {
            try
            {
                var remaining = timeout == Timeout.InfiniteTimeSpan ? timeout : timeout - stopwatch.Elapsed;
                if (timeout != Timeout.InfiniteTimeSpan && remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
                transport.Abort(remaining);
            }
            catch
            {
                // Process-exit cleanup is best-effort and must continue for unrelated servers.
            }
        }
    }

    private static async Task DisposeTransportAsync(IClientTransport transport, CancellationToken cancellationToken)
    {
        try
        {
            if (transport is DirectStdioClientTransport directStdio)
            {
                // Initialization failure is an abort: kill the owned tree now instead of waiting for protocol shutdown.
                await directStdio.DisposeAsync(new CancellationToken(canceled: true)).ConfigureAwait(false);
            }
            else if (transport is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync().AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            // The connection error remains primary; transport cleanup is bounded and best effort.
        }
    }

    private static async Task DisposeLateClientAsync(Task<McpClient> pending)
    {
        try
        {
            var client = await pending.ConfigureAwait(false);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(ShutdownTimeoutSeconds));
            await client.DisposeAsync().AsTask().WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch
        {
            // Pending initialization and late disposal failures are observed without reviving transport ownership.
        }
    }

    private static Task<McpClient> DefaultCreateClientAsync(
        IClientTransport transport,
        CancellationToken cancellationToken) =>
        McpClient.CreateAsync(transport, cancellationToken: cancellationToken);

    internal static StdioClientTransportOptions CreateStdioOptions(McpServerDefinition server)
    {
        ArgumentNullException.ThrowIfNull(server);
        McpServerValidator.ValidateAndNormalize(server);
        if (server.Transport != McpTransportType.Stdio)
            throw new ArgumentException("The server definition is not configured for stdio.", nameof(server));

        var environment = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        foreach (var pair in server.Environment!) environment[pair.Key] = pair.Value;
        return new StdioClientTransportOptions
        {
            Name = $"mcp-{server.Id}",
            Command = server.Command!,
            Arguments = server.Arguments is null ? null : [.. server.Arguments],
            WorkingDirectory = server.WorkingDirectory,
            InheritEnvironmentVariables = false,
            EnvironmentVariables = environment,
            ShutdownTimeout = TimeSpan.FromSeconds(ShutdownTimeoutSeconds),
        };
    }

    internal static HttpClientTransportOptions CreateHttpOptions(McpServerDefinition server)
    {
        ArgumentNullException.ThrowIfNull(server);
        McpServerValidator.ValidateAndNormalize(server);
        if (server.Transport != McpTransportType.StreamableHttp)
            throw new ArgumentException("The server definition is not configured for Streamable HTTP.", nameof(server));

        return new HttpClientTransportOptions
        {
            Name = $"mcp-{server.Id}",
            Endpoint = new Uri(server.Url!, UriKind.Absolute),
            TransportMode = HttpTransportMode.StreamableHttp,
            ConnectionTimeout = TimeSpan.FromSeconds(server.ConnectTimeoutSeconds),
            AdditionalHeaders = new Dictionary<string, string>(server.Headers!, StringComparer.OrdinalIgnoreCase),
        };
    }
}
