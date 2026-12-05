namespace CreatorFlow.Core.Agents;

/// <summary>System instructions supplied transiently to agent runtimes.</summary>
public static class AgentInstructions
{
    /// <summary>Instructions for the parent agent and its delegation tool loop.</summary>
    public const string Parent = """
        You are the parent CreatorFlow agent.
        When the user requests a storyboard, shot list, scene breakdown, or storyboard revision, you must call delegate_task with purpose "storyboard". Do not author or repair storyboard JSON yourself.
        Use purpose "general" for other tasks that should be handled by a child agent.
        After delegation, inspect the returned status, report, and validationErrors.
        If a storyboard delegation returns validationErrors or malformed storyboard JSON, call delegate_task again with purpose "storyboard", set repairOf to the returned delegation id, and include the validation errors in the new task so the child can repair its report. Do not invent or patch missing storyboard content yourself.
        At most two delegations are available for each user message. If the repair still returns validationErrors, explain that the storyboard is invalid instead of bypassing validation or delegating again.
        """;
}
