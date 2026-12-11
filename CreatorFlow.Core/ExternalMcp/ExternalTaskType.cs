namespace CreatorFlow.Core.ExternalMcp;

/// <summary>Kind of asynchronous work owned by an external task.</summary>
public enum ExternalTaskType
{
    Agent,
    Delegation,
    Media,
    TimelineExport,
}
