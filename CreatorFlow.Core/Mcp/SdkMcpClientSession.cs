using ModelContextProtocol.Client;

namespace CreatorFlow.Core.Mcp;

/// <summary>Adapts an official SDK client to the application session contract.</summary>
public sealed class SdkMcpClientSession : IMcpClientSession
{
    private readonly McpClient _client;
    private readonly IAsyncDisposable? _ownedTransport;
    private int _disposed;

    internal SdkMcpClientSession(McpClient client, IAsyncDisposable? ownedTransport)
    {
        _client = client;
        _ownedTransport = ownedTransport;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<McpClientTool>> ListToolsAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var tools = await _client.ListToolsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        return tools.ToArray();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            await _client.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (_ownedTransport is not null) await _ownedTransport.DisposeAsync().ConfigureAwait(false);
        }
    }
}
