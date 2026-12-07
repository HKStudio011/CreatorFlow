using ModelContextProtocol.Client;

namespace CreatorFlow.Core.Mcp;

/// <summary>Owns one connected MCP client session.</summary>
public interface IMcpClientSession : IAsyncDisposable
{
    /// <summary>Lists every tool exposed by the connected server.</summary>
    Task<IReadOnlyList<McpClientTool>> ListToolsAsync(CancellationToken cancellationToken);
}
