namespace CreatorFlow.Core.ExternalMcp;

/// <summary>Configures the optional external Streamable HTTP MCP server.</summary>
public sealed class McpServerSettings
{
    /// <summary>Enables the external MCP listener. Disabled by default.</summary>
    public bool Enabled { get; set; }

    /// <summary>Allows a selected private-network interface instead of loopback-only HTTP.</summary>
    public bool AllowPrivateNetwork { get; set; }

    /// <summary>Single interface address to bind; defaults to IPv4 loopback.</summary>
    public string BindAddress { get; set; } = "127.0.0.1";

    /// <summary>TCP listener port; defaults to 8765.</summary>
    public int Port { get; set; } = 8765;

    /// <summary>Bearer token persisted as a 32-byte random base64url value by the settings store.</summary>
    public string Token { get; set; } = "";

    /// <summary>Host names or IP addresses accepted in request Host headers for private-network hosting.</summary>
    public List<string> AllowedHosts { get; set; } = [];

    /// <summary>Approved client networks in CIDR notation. Empty means no private-network clients.</summary>
    public List<string> AllowedClientCidrs { get; set; } = [];

    /// <summary>Explicit external MCP tool allowlist. Empty means every tool is disabled.</summary>
    public List<string> EnabledTools { get; set; } = [];

    /// <summary>Explicit project permission allowlist. Empty means no project is exposed.</summary>
    public List<McpProjectPermission> Projects { get; set; } = [];

    /// <summary>Local PFX certificate path required for private-network HTTPS.</summary>
    public string? TlsCertificatePath { get; set; }

    /// <summary>PFX certificate password required for private-network HTTPS.</summary>
    public string? TlsCertificatePassword { get; set; }
}
