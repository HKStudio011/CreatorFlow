using ModelContextProtocol.Client;

namespace CreatorFlow.Core.Mcp;

/// <summary>Creates MCP sessions using official SDK transports.</summary>
public sealed class SdkMcpClientSessionFactory : IMcpClientSessionFactory
{
    internal const int ShutdownTimeoutSeconds = 10;

    /// <inheritdoc />
    public async Task<IMcpClientSession> ConnectAsync(McpServerDefinition server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        IClientTransport transport = server.Transport switch
        {
            McpTransportType.Stdio => new DirectStdioClientTransport(CreateStdioOptions(server)),
            McpTransportType.StreamableHttp => new HttpClientTransport(CreateHttpOptions(server)),
            _ => throw new ArgumentException("MCP transport is not supported.", nameof(server)),
        };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(server.ConnectTimeoutSeconds));
        try
        {
            var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token).ConfigureAwait(false);
            return new SdkMcpClientSession(client, transport as IAsyncDisposable);
        }
        catch (Exception error)
        {
            if (transport is IAsyncDisposable disposable) await disposable.DisposeAsync().ConfigureAwait(false);
            if (error is OperationCanceledException && !cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
                throw new TimeoutException($"MCP server '{server.Id}' did not connect within {server.ConnectTimeoutSeconds} seconds.", error);
            throw;
        }
    }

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
