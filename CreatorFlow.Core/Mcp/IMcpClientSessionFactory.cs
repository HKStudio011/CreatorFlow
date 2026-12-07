namespace CreatorFlow.Core.Mcp;

/// <summary>Creates connected sessions for validated MCP server definitions.</summary>
public interface IMcpClientSessionFactory
{
    /// <summary>Connects and initializes one MCP client session.</summary>
    Task<IMcpClientSession> ConnectAsync(McpServerDefinition server, CancellationToken cancellationToken);
}
