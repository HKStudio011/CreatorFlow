namespace CreatorFlow.Core.Agents;

/// <summary>Purpose of a task delegated to a child agent.</summary>
public enum DelegationPurpose
{
    /// <summary>A general-purpose delegated task.</summary>
    General,

    /// <summary>A task that produces a storyboard draft.</summary>
    Storyboard,
}
