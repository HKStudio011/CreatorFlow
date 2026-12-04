namespace CreatorFlow.Core.Media;

/// <summary>Kind of media a task produces.</summary>
public enum MediaTaskType
{
    /// <summary>Text prompt → image.</summary>
    TextToImage,

    /// <summary>Image (+prompt) → image variation.</summary>
    ImageToImage,

    /// <summary>Text prompt → video.</summary>
    TextToVideo,

    /// <summary>Image (+prompt) → video.</summary>
    ImageToVideo,
}

/// <summary>
/// A generation task tracked in <c>mediaTasks/&lt;id&gt;.json</c> so its state
/// and outputs survive an app restart.
/// </summary>
public sealed class MediaTask
{
    /// <summary>Stable task id (GUID string, also the file name).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>What kind of media this task produces.</summary>
    public MediaTaskType Type { get; set; }

    /// <summary>Current lifecycle status.</summary>
    public MediaTaskStatus Status { get; set; } = MediaTaskStatus.Pending;

    /// <summary>User prompt.</summary>
    public string Prompt { get; set; } = "";

    /// <summary>Workflow name/template used (e.g. "text2img").</summary>
    public string Workflow { get; set; } = "text2img";

    /// <summary>Optional generation parameters (model, steps, cfg, seed...).</summary>
    public Dictionary<string, string> Params { get; set; } = new();

    /// <summary>Provider-side prompt id returned by ComfyUI after submission.</summary>
    public string? PromptId { get; set; }

    /// <summary>Provider output file paths (image/video results).</summary>
    public List<string> OutputPaths { get; set; } = [];

    /// <summary>Last error message, if the task failed.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>Latest progress (step N of M), if known.</summary>
    public int? ProgressValue { get; set; }

    /// <summary>Latest progress total (M), if known.</summary>
    public int? ProgressMax { get; set; }

    /// <summary>UTC creation time.</summary>
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>UTC time of the last status/progress update.</summary>
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}
