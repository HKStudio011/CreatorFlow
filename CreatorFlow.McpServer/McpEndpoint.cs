namespace CreatorFlow.McpServer;

/// <summary>Observed lifecycle of the shared external MCP listener.</summary>
public enum McpServerHostState
{
    Stopped,
    Starting,
    Listening,
    Stopping,
    Error,
}

/// <summary>Describes the observed MCP listener after the host has bound its socket.</summary>
/// <param name="Url">Absolute Streamable HTTP MCP endpoint, including the actual bound port and <c>/mcp</c> path.</param>
/// <param name="IsPrivateNetwork">Whether the listener uses the private-network HTTPS profile.</param>
/// <param name="CertificateFingerprint">Lowercase SHA-256 certificate fingerprint for HTTPS, otherwise null.</param>
public sealed record McpEndpoint(string Url, bool IsPrivateNetwork, string? CertificateFingerprint);
