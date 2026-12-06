namespace CreatorFlow.Core.Automations;

/// <summary>Supported schedules for an in-app automation.</summary>
public enum AutomationScheduleType
{
    /// <summary>Run once at a configured UTC time.</summary>
    Once,

    /// <summary>Run repeatedly after a configured number of seconds.</summary>
    Interval,
}
