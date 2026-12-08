namespace CreatorFlow.Core.Mcp;

/// <summary>Observed runtime state of one MCP server connection.</summary>
public enum McpConnectionHealthStatus
{
    /// <summary>The server is disabled by configuration or its manager has been disposed.</summary>
    Disabled,

    /// <summary>No successful connection is currently known.</summary>
    Unknown,

    /// <summary>A connection or discovery operation is in progress.</summary>
    Connecting,

    /// <summary>A connection and tool listing completed successfully.</summary>
    Connected,

    /// <summary>The most recent connection or discovery operation failed.</summary>
    Error,
}

/// <summary>Immutable health snapshot for one configured MCP server.</summary>
/// <param name="ServerId">Configured server identifier.</param>
/// <param name="Status">Last observed runtime state.</param>
/// <param name="LastError">Last operation error, which callers must redact before display.</param>
/// <param name="LastTransitionUtc">UTC time of this health transition.</param>
public sealed record McpConnectionHealth(
    string ServerId,
    McpConnectionHealthStatus Status,
    string? LastError,
    DateTimeOffset LastTransitionUtc);
