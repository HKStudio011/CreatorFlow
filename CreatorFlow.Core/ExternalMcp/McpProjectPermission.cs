namespace CreatorFlow.Core.ExternalMcp;

/// <summary>Defines the explicit external MCP capabilities granted to one project.</summary>
public sealed class McpProjectPermission
{
    /// <summary>Direct child project name to expose.</summary>
    public string ProjectName { get; set; } = "";

    /// <summary>Allows project discovery and read-only tools.</summary>
    public bool Read { get; set; }

    /// <summary>Allows project mutations. Requires <see cref="Read"/>.</summary>
    public bool Write { get; set; }

    /// <summary>Allows agent tasks. Requires <see cref="Read"/> and <see cref="Write"/>.</summary>
    public bool Agent { get; set; }

    /// <summary>Allows delegation tasks. Requires <see cref="Agent"/>.</summary>
    public bool Delegation { get; set; }

    /// <summary>Allows media generation. Requires <see cref="Read"/> and <see cref="Write"/>.</summary>
    public bool Media { get; set; }

    /// <summary>Allows timeline mutations and export. Requires <see cref="Read"/> and <see cref="Write"/>.</summary>
    public bool Timeline { get; set; }

    /// <summary>Allows approved external MCP calls. Requires <see cref="Read"/>.</summary>
    public bool ExternalMcp { get; set; }

    /// <summary>Explicit skill ids available to external agent runs.</summary>
    public List<string> EnabledSkillIds { get; set; } = [];
}
