namespace CreatorFlow.Core.Agents;

/// <summary>
/// Audit record for a task delegated to a child agent, persisted to
/// <c>delegations/&lt;id&gt;.json</c>.
/// </summary>
public sealed class DelegationRecord
{
    /// <summary>Stable identifier, also used as the delegation file name.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Identifier of the parent chat session that requested the delegation.</summary>
    public string ParentSessionId { get; set; } = "";

    /// <summary>UTC timestamp of the parent user message that owns the delegation budget.</summary>
    public DateTime ParentMessageUtc { get; set; }

    /// <summary>Identifier of the child session created for the delegation.</summary>
    public string ChildSessionId { get; set; } = "";

    /// <summary>Purpose of the delegated task.</summary>
    public DelegationPurpose Purpose { get; set; } = DelegationPurpose.General;

    /// <summary>Identifier of the earlier delegation being repaired, if applicable.</summary>
    public string? RepairOf { get; set; }

    /// <summary>Task instructions supplied to the child agent.</summary>
    public string Task { get; set; } = "";

    /// <summary>Current execution status.</summary>
    public DelegationStatus Status { get; set; } = DelegationStatus.Pending;

    /// <summary>Raw report returned by the child agent.</summary>
    public string Report { get; set; } = "";

    /// <summary>Validation errors produced from the child report.</summary>
    public List<string> ValidationErrors { get; set; } = [];

    /// <summary>Error or timeout details, if the delegation did not complete successfully.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>UTC creation time.</summary>
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>UTC time when the child agent started, if applicable.</summary>
    public DateTime? StartedUtc { get; set; }

    /// <summary>UTC time when execution finished, if applicable.</summary>
    public DateTime? CompletedUtc { get; set; }
}
