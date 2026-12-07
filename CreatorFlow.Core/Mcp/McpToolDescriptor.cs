namespace CreatorFlow.Core.Mcp;

/// <summary>Describes one discovered MCP tool and its effective enabled state.</summary>
public sealed class McpToolDescriptor
{
    /// <summary>Identifier of the server that supplied the tool.</summary>
    public string ServerId { get; init; } = "";

    /// <summary>Original protocol tool name.</summary>
    public string OriginalName { get; init; } = "";

    /// <summary>Collision-free model-facing tool identifier.</summary>
    public string ExposedId { get; init; } = "";

    /// <summary>Human-readable tool description.</summary>
    public string Description { get; init; } = "";

    /// <summary>Whether the server and this exact tool are enabled.</summary>
    public bool Enabled { get; init; }
}
