using CreatorFlow.Core.ExternalMcp;

namespace CreatorFlow.Core.Mcp;

/// <summary>Contains the deterministic result of one MCP connection or discovery operation.</summary>
public sealed class McpDiscoveryResult
{
    /// <summary>Identifier of the server that was queried.</summary>
    public string ServerId { get; init; } = "";

    /// <summary>Discovered tools, or an empty list for connection-only tests and failures.</summary>
    public IReadOnlyList<McpToolDescriptor> Tools { get; init; } = [];

    /// <summary>The same discovered tools with external execution classifications; empty for tests and failures.</summary>
    public IReadOnlyList<McpExternalToolDescriptor> ExternalTools { get; init; } = [];

    /// <summary>Operation error, or null when the operation succeeded.</summary>
    public string? Error { get; init; }
}
