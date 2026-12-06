namespace CreatorFlow.Core.Automations;

/// <summary>
/// A declarative skill automation persisted to <c>automations/&lt;id&gt;.json</c>.
/// </summary>
public sealed class AutomationDefinition
{
    /// <summary>Stable identifier, also used as the automation file name.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Human-readable automation name.</summary>
    public string Name { get; set; } = "";

    /// <summary>Identifier of the parent session that owns this automation.</summary>
    public string OwnerSessionId { get; set; } = "";

    /// <summary>Identifier of the declarative skill to execute.</summary>
    public string SkillId { get; set; } = "";

    /// <summary>Effective task sent to the agent, after optional skill fallback.</summary>
    public string Task { get; set; } = "";

    /// <summary>One-shot or interval schedule.</summary>
    public AutomationScheduleType ScheduleType { get; set; } = AutomationScheduleType.Once;

    /// <summary>UTC time for a one-shot run, if applicable.</summary>
    public DateTime? AtUtc { get; set; }

    /// <summary>Number of seconds between interval runs, if applicable.</summary>
    public int? IntervalSeconds { get; set; }

    /// <summary>Whether scheduled execution is enabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>UTC time of the next scheduled run, if any.</summary>
    public DateTime? NextRunUtc { get; set; }

    /// <summary>UTC time when the automation last ran, if any.</summary>
    public DateTime? LastRunUtc { get; set; }

    /// <summary>UTC creation time.</summary>
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>UTC time of the last definition update.</summary>
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}
