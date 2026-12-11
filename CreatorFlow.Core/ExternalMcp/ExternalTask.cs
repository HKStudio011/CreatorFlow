namespace CreatorFlow.Core.ExternalMcp;

/// <summary>Audit and execution record persisted at <c>externalTasks/&lt;id&gt;.json</c>.</summary>
public sealed class ExternalTask
{
    /// <summary>Stable task identifier, also used as the JSON file name.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Name of the project that owns this task.</summary>
    public string ProjectName { get; set; } = "";

    /// <summary>Kind of external work.</summary>
    public ExternalTaskType Type { get; set; }

    /// <summary>Current lifecycle state.</summary>
    public ExternalTaskStatus Status { get; set; } = ExternalTaskStatus.Queued;

    /// <summary>UTC creation time.</summary>
    public DateTime CreatedUtc { get; set; }

    /// <summary>UTC execution start time, if execution began.</summary>
    public DateTime? StartedUtc { get; set; }

    /// <summary>UTC terminal completion time, if the task reached a terminal state.</summary>
    public DateTime? CompletedUtc { get; set; }

    /// <summary>Overall progress from zero through one.</summary>
    public double Progress { get; set; }

    /// <summary>Bounded task output.</summary>
    public string Output { get; set; } = "";

    /// <summary>Sanitized, bounded error text.</summary>
    public string? Error { get; set; }

    /// <summary>Optional linked agent session identifier.</summary>
    public string? SessionId { get; set; }

    /// <summary>Optional linked delegation identifier.</summary>
    public string? DelegationId { get; set; }

    /// <summary>Optional linked media task identifier.</summary>
    public string? MediaTaskId { get; set; }

    /// <summary>Optional workspace-relative export path.</summary>
    public string? ExportPath { get; set; }

    /// <summary>Redacted SHA-256 audit principal; never an authorization identity.</summary>
    public string ClientIdHash { get; set; } = "";

    /// <summary>Redacted connected-client audit metadata.</summary>
    public string ClientIp { get; set; } = "";

    /// <summary>Whether owned cancellation was requested.</summary>
    public bool CancellationRequested { get; set; }

    /// <summary>Stable, sanitized terminal failure category.</summary>
    public string? FailureReason { get; set; }

    internal ExternalTask Copy() => (ExternalTask)MemberwiseClone();
}
