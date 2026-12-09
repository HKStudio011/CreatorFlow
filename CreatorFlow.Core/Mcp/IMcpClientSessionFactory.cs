namespace CreatorFlow.Core.Mcp;

/// <summary>Creates connected sessions for validated MCP server definitions.</summary>
public interface IMcpClientSessionFactory
{
    /// <summary>Connects and initializes one MCP client session.</summary>
    Task<IMcpClientSession> ConnectAsync(McpServerDefinition server, CancellationToken cancellationToken);
}

/// <summary>Immediately aborts OS processes owned by a session factory during process exit.</summary>
internal interface IMcpProcessExitCleanup
{
    void AbortOwnedProcesses();
    void AbortOwnedProcesses(TimeSpan timeout);
}
