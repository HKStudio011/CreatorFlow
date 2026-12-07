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
        if (_ownedTransport is DirectStdioClientTransport directStdio)
        {
            using var deadline = new CancellationTokenSource(directStdio.ShutdownTimeout);
            try
            {
                await _client.DisposeAsync().AsTask().WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                // The transport receives the same expired deadline and must kill cleanup immediately.
            }
            finally
            {
                await directStdio.DisposeAsync(deadline.Token).ConfigureAwait(false);
            }
            return;
        }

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
