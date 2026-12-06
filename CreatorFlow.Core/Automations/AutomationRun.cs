namespace CreatorFlow.Core.Automations;

/// <summary>
/// Audit record for an automation execution, persisted to <c>automationRuns/&lt;id&gt;.json</c>.
/// </summary>
public sealed class AutomationRun
{
    private List<string> _excludedTools = [];

    /// <summary>Stable identifier, also used as the run file name.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Identifier of the automation that owns this run.</summary>
    public string AutomationId { get; set; } = "";

    /// <summary>Identifier of the parent session that owns the automation.</summary>
    public string OwnerSessionId { get; set; } = "";

    /// <summary>Identifier of the child session created for this run.</summary>
    public string SessionId { get; set; } = "";

    /// <summary>Identifier of the declarative skill executed by this run.</summary>
    public string SkillId { get; set; } = "";

    /// <summary>Scheduled, manual, or missed trigger.</summary>
    public AutomationRunTrigger Trigger { get; set; } = AutomationRunTrigger.Scheduled;

    /// <summary>Current execution lifecycle status.</summary>
    public AutomationRunStatus Status { get; set; } = AutomationRunStatus.Queued;

    /// <summary>Agent output retained for audit, capped when saved.</summary>
    public string Output { get; set; } = "";

    /// <summary>Error details retained for audit, capped when saved.</summary>
    public string Error { get; set; } = "";

    /// <summary>Registered tools deliberately excluded from the automation run.</summary>
    public List<string> ExcludedTools
    {
        get => _excludedTools;
        set => _excludedTools = value ?? [];
    }

    /// <summary>UTC time when agent execution started, if applicable.</summary>
    public DateTime? StartedUtc { get; set; }

    /// <summary>UTC time when execution finished, if applicable.</summary>
    public DateTime? CompletedUtc { get; set; }
}
