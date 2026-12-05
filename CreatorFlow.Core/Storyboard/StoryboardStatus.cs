namespace CreatorFlow.Core.Storyboard;

/// <summary>Review lifecycle of a storyboard draft.</summary>
public enum StoryboardStatus
{
    /// <summary>Valid and awaiting the user's apply or cancel decision.</summary>
    Pending,

    /// <summary>Rejected by schema or content validation.</summary>
    Invalid,

    /// <summary>Applied to the canvas by the user.</summary>
    Applied,

    /// <summary>Cancelled by the user without applying it.</summary>
    Cancelled,

    /// <summary>Superseded by a newer draft for the same parent session.</summary>
    Stale,
}
