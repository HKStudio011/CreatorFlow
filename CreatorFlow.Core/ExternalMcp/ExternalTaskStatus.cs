namespace CreatorFlow.Core.ExternalMcp;

/// <summary>Persisted lifecycle state of an external task.</summary>
public enum ExternalTaskStatus
{
    Queued,
    Running,
    Done,
    Error,
    Canceled,
}
