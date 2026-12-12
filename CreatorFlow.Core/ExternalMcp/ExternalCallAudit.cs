namespace CreatorFlow.Core.ExternalMcp;

/// <summary>Terminal state of an external MCP tool invocation.</summary>
public enum ExternalCallAuditStatus
{
    Done,
    Error,
    Denied,
    Canceled,
}

/// <summary>One redacted audit record for an authenticated external MCP tool call.</summary>
public sealed class ExternalCallAudit
{
    /// <summary>Unique audit identifier used as the JSON file name.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Lowercase SHA-256 principal identifier; never the raw bearer token.</summary>
    public string ClientIdHash { get; set; } = "";

    /// <summary>Connected client IP string supplied by the authentication middleware.</summary>
    public string ClientIp { get; set; } = "";

    /// <summary>Requested project name, or empty for workspace-level calls.</summary>
    public string ProjectName { get; set; } = "";

    /// <summary>External MCP tool identifier.</summary>
    public string Tool { get; set; } = "";

    /// <summary>Optional external task identifier for task-producing tools.</summary>
    public string? TaskId { get; set; }

    /// <summary>Target client MCP server id for an external tool call.</summary>
    public string? ExternalServerId { get; set; }

    /// <summary>Target original MCP tool name for an external tool call.</summary>
    public string? ExternalToolName { get; set; }

    /// <summary>Terminal invocation state.</summary>
    public ExternalCallAuditStatus Status { get; set; }

    /// <summary>UTC time at which invocation processing started.</summary>
    public DateTime StartedUtc { get; set; }

    /// <summary>UTC time at which invocation processing completed.</summary>
    public DateTime CompletedUtc { get; set; }

    /// <summary>Elapsed invocation time in milliseconds.</summary>
    public long DurationMs { get; set; }

    /// <summary>Redacted argument preview, capped at 4,000 characters.</summary>
    public string ArgumentsPreview { get; set; } = "";

    /// <summary>Redacted result preview, capped at 4,000 characters.</summary>
    public string ResultPreview { get; set; } = "";

    /// <summary>Sanitized and redacted error preview, capped at 4,000 characters.</summary>
    public string? Error { get; set; }
}
