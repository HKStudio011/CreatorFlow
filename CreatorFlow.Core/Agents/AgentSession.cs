namespace CreatorFlow.Core.Agents;

/// <summary>
/// A chat session inside a project, persisted to <c>agents/&lt;id&gt;.json</c>.
/// </summary>
public sealed class AgentSession
{
    private List<string> _enabledSkillIds = [];

    /// <summary>Stable identifier (GUID string, also the file name).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Display title (user-editable).</summary>
    public string Title { get; set; } = "Phiên mới";

    /// <summary>Parent session identifier for a delegated child session; null for normal sessions.</summary>
    public string? ParentSessionId { get; set; }

    /// <summary>Identifiers of declarative skills enabled for this parent session.</summary>
    public List<string> EnabledSkillIds
    {
        get => _enabledSkillIds;
        set => _enabledSkillIds = value ?? [];
    }

    /// <summary>UTC creation time.</summary>
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Messages in chronological order.</summary>
    public List<AgentMessage> Messages { get; set; } = [];
}
