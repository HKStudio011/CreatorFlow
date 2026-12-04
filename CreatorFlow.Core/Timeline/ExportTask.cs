namespace CreatorFlow.Core.Timeline;

/// <summary>Progress and outcome information for one MP4 export operation.</summary>
public sealed class ExportTask
{
    /// <summary>Stable task identifier, also used for its temporary work directory.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Current lifecycle status: pending, running, done, or error.</summary>
    public string Status { get; set; } = "pending";

    /// <summary>Workspace-relative asset path of the clip currently being normalized.</summary>
    public string? CurrentClip { get; set; }

    /// <summary>Overall progress from zero through one.</summary>
    public double Progress { get; set; }

    /// <summary>Workspace-relative MP4 path, set only after a successful export.</summary>
    public string? OutputPath { get; set; }

    /// <summary>Most recent export error, if the operation failed.</summary>
    public string? ErrorMessage { get; set; }
}
