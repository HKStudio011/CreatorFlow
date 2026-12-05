namespace CreatorFlow.Core.Agents;

/// <summary>Execution status of a delegated task.</summary>
public enum DelegationStatus
{
    /// <summary>The delegation has been recorded but has not started.</summary>
    Pending,

    /// <summary>The child agent is currently running.</summary>
    Running,

    /// <summary>The child agent completed successfully.</summary>
    Done,

    /// <summary>The delegation failed with an error.</summary>
    Error,

    /// <summary>The delegation exceeded its time limit.</summary>
    Timeout,
}
