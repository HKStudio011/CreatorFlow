namespace CreatorFlow.Core.Automations;

/// <summary>Reason an automation run record was created.</summary>
public enum AutomationRunTrigger
{
    /// <summary>The automation reached its scheduled time.</summary>
    Scheduled,

    /// <summary>The user requested an immediate run.</summary>
    Manual,

    /// <summary>The app was closed when the scheduled time passed.</summary>
    Missed,
}
