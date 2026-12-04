namespace CreatorFlow.Core.Media;

/// <summary>
/// Abstraction over a media generation provider (ComfyUI first, others later).
/// </summary>
public interface IMediaProvider
{
    /// <summary>Submits a generation and returns the tracked task.</summary>
    Task<MediaTask> SubmitAsync(MediaTaskType type, string prompt, System.Text.Json.JsonDocument workflow, CancellationToken ct = default);

    /// <summary>Downloads the task's outputs into the project's assets folder and returns their relative paths.</summary>
    Task<IReadOnlyList<string>> DownloadAsync(MediaTask task, CancellationToken ct = default);
}
