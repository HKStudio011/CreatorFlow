namespace CreatorFlow.Core.Storyboard;

/// <summary>
/// A parsed storyboard awaiting review or recording the user's apply/cancel decision.
/// </summary>
public sealed class StoryboardDraft
{
    /// <summary>Stable identifier, also used as the storyboard file name.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Identifier of the delegation that produced this draft.</summary>
    public string DelegationId { get; set; } = "";

    /// <summary>Identifier of the parent chat session that owns this draft.</summary>
    public string ParentSessionId { get; set; } = "";

    /// <summary>Display title of the storyboard.</summary>
    public string Title { get; set; } = "";

    /// <summary>Shots in their zero-based storyboard order.</summary>
    public List<StoryboardShot> Shots { get; set; } = [];

    /// <summary>Schema or validation errors produced while parsing the draft.</summary>
    public List<string> ValidationErrors { get; set; } = [];

    /// <summary>Current review lifecycle status.</summary>
    public StoryboardStatus Status { get; set; } = StoryboardStatus.Pending;

    /// <summary>Identifier of the newer draft that superseded this one, if stale.</summary>
    public string? SupersededById { get; set; }

    /// <summary>UTC creation time.</summary>
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>UTC time when the user applied the draft, if applicable.</summary>
    public DateTime? AppliedUtc { get; set; }

    /// <summary>UTC time when the user cancelled the draft, if applicable.</summary>
    public DateTime? CancelledUtc { get; set; }

    /// <summary>UTC time when a newer draft superseded this one, if applicable.</summary>
    public DateTime? StaleUtc { get; set; }
}
