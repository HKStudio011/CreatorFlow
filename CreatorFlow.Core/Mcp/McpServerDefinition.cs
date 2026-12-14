namespace CreatorFlow.Core.Mcp;

/// <summary>Global configuration and saved tool permissions for one MCP server.</summary>
public sealed class McpServerDefinition
{
    /// <summary>Stable server identifier containing only lowercase ASCII letters, digits, and hyphens.</summary>
    public string Id { get; set; } = "";

    /// <summary>Human-readable server name.</summary>
    public string Name { get; set; } = "";

    /// <summary>Whether this server is enabled for agent tool use.</summary>
    public bool Enabled { get; set; }

    /// <summary>Transport used to connect to the server.</summary>
    public McpTransportType Transport { get; set; }

    /// <summary>Executable name or path for a stdio server; null for HTTP.</summary>
    public string? Command { get; set; }

    /// <summary>Executable arguments for a stdio server; null for HTTP.</summary>
    public List<string>? Arguments { get; set; }

    /// <summary>Optional working directory for a stdio server; null for HTTP.</summary>
    public string? WorkingDirectory { get; set; }

    /// <summary>Configured child-process environment overrides for stdio; null for HTTP.</summary>
    public Dictionary<string, string>? Environment { get; set; }

    /// <summary>Absolute server endpoint for Streamable HTTP; null for stdio.</summary>
    public string? Url { get; set; }

    /// <summary>Configured HTTP request headers for Streamable HTTP; null for stdio.</summary>
    public Dictionary<string, string>? Headers { get; set; }

    /// <summary>Exposed tool ids explicitly enabled by the user; absent tools default to OFF.</summary>
    public List<string> EnabledTools { get; set; } = [];

    /// <summary>Exposed tool ids explicitly approved for external MCP access; empty by default.</summary>
    public List<string> ExternalAllowedTools { get; set; } = [];

    /// <summary>User-reviewed read-only tool ids trusted for external calls; empty by default.</summary>
    public List<string> TrustedReadOnlyTools { get; set; } = [];

    /// <summary>Exposed tool ids explicitly approved for destructive external calls; empty by default.</summary>
    public List<string> DestructiveAllowedTools { get; set; } = [];

    /// <summary>Connection timeout in seconds. Defaults to 15 seconds.</summary>
    public int ConnectTimeoutSeconds { get; set; } = 15;

    /// <summary>Tool-call timeout in seconds. Defaults to 60 seconds.</summary>
    public int CallTimeoutSeconds { get; set; } = 60;
}
