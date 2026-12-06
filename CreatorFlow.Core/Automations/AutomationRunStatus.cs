namespace CreatorFlow.Core.Automations;

/// <summary>Execution lifecycle of an automation run.</summary>
public enum AutomationRunStatus
{
    /// <summary>The run is waiting for the global agent-run lock.</summary>
    Queued,

    /// <summary>The agent is currently executing the run.</summary>
    Running,

    /// <summary>The run completed successfully.</summary>
    Done,

    /// <summary>The run failed with an error.</summary>
    Error,

    /// <summary>The run was skipped without executing the agent.</summary>
    Skipped,
}
