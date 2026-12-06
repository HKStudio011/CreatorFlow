namespace CreatorFlow.Core.Automations;

/// <summary>Validates and normalizes automation definitions before persistence or execution.</summary>
public static class AutomationValidator
{
    /// <summary>
    /// Applies the skill fallback task, validates required fields and schedule bounds,
    /// and initializes the next run using the supplied UTC clock value.
    /// </summary>
    public static AutomationDefinition ValidateAndNormalize(
        AutomationDefinition definition,
        string? fallbackTask,
        DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(definition);

        definition.OwnerSessionId = definition.OwnerSessionId?.Trim() ?? "";
        definition.SkillId = definition.SkillId?.Trim() ?? "";
        var effectiveTask = string.IsNullOrWhiteSpace(definition.Task)
            ? fallbackTask?.Trim() ?? ""
            : definition.Task.Trim();

        if (definition.OwnerSessionId.Length == 0)
            throw new ArgumentException("Automation owner session id is required.", nameof(definition));
        if (definition.SkillId.Length == 0)
            throw new ArgumentException("Automation skill id is required.", nameof(definition));
        if (effectiveTask.Length == 0)
            throw new ArgumentException("Automation task or skill default task is required.", nameof(definition));

        definition.Task = effectiveTask;
        switch (definition.ScheduleType)
        {
            case AutomationScheduleType.Once:
                if (definition.AtUtc is not { } atUtc || atUtc <= nowUtc)
                    throw new ArgumentException("One-shot automation atUtc must be in the future.", nameof(definition));
                definition.NextRunUtc = atUtc;
                definition.IntervalSeconds = null;
                break;

            case AutomationScheduleType.Interval:
                if (definition.IntervalSeconds is not { } intervalSeconds || intervalSeconds < 60)
                    throw new ArgumentException("Automation interval must be at least 60 seconds.", nameof(definition));
                definition.AtUtc = null;
                definition.NextRunUtc ??= nowUtc.AddSeconds(intervalSeconds);
                break;

            default:
                throw new ArgumentException("Automation schedule type is not supported.", nameof(definition));
        }

        return definition;
    }
}
