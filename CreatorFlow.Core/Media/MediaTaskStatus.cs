namespace CreatorFlow.Core.Media;

/// <summary>Lifecycle of a media generation task.</summary>
public enum MediaTaskStatus
{
    /// <summary>Created but not yet submitted to the provider.</summary>
    Pending,

    /// <summary>Submitted and currently generating.</summary>
    Running,

    /// <summary>Finished successfully with output(s).</summary>
    Done,

    /// <summary>Failed (server error, validation error, or connection loss).</summary>
    Error,
}
