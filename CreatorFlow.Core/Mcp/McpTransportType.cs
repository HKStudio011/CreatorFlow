namespace CreatorFlow.Core.Mcp;

/// <summary>Supported MCP client transports.</summary>
public enum McpTransportType
{
    /// <summary>Launch a user-configured executable and communicate over standard I/O.</summary>
    Stdio,

    /// <summary>Connect to an MCP endpoint using Streamable HTTP.</summary>
    StreamableHttp,
}
