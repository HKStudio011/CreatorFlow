namespace CreatorFlow.Core.Mcp;

/// <summary>Terminal state of an audited MCP tool invocation.</summary>
public enum McpCallAuditStatus
{
    Done,
    Error,
    Denied,
}

/// <summary>Identifies the parent session and optional automation run for MCP call audits.</summary>
public sealed record McpCallAuditContext(string SessionId, string? AutomationRunId);

/// <summary>One redacted, project-scoped record of an MCP tool invocation.</summary>
public sealed class McpCallAudit
{
    /// <summary>Unique audit identifier used as the file name.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Configured server identifier.</summary>
    public string ServerId { get; set; } = "";

    /// <summary>Original protocol tool name sent to the server.</summary>
    public string OriginalName { get; set; } = "";

    /// <summary>Collision-free model-facing tool identifier.</summary>
    public string ExposedId { get; set; } = "";

    /// <summary>Parent agent session identifier.</summary>
    public string SessionId { get; set; } = "";

    /// <summary>Optional automation run identifier.</summary>
    public string? AutomationRunId { get; set; }

    /// <summary>Terminal invocation state.</summary>
    public McpCallAuditStatus Status { get; set; }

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

    /// <summary>Stable error category, when the call did not complete successfully.</summary>
    public string? ErrorCategory { get; set; }

    /// <summary>Redacted error preview, capped at 4,000 characters.</summary>
    public string? ErrorMessage { get; set; }
}
