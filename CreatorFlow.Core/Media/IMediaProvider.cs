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

/// <summary>Optional provider capability for uploading a guarded image before an input-driven generation.</summary>
public interface IMediaInputProvider
{
    /// <summary>Uploads one image and returns the provider-side image name used by a built-in graph.</summary>
    Task<string> UploadInputAsync(string absolutePath, CancellationToken ct = default);
}

/// <summary>Optional provider capability for cancelling a submitted generation.</summary>
public interface IMediaProviderCancellation
{
    /// <summary>Cancels the provider-side prompt, or reports that it already completed.</summary>
    Task<ComfyUiCancellationResult> CancelAsync(MediaTask task, CancellationToken ct = default);
}

/// <summary>Exposes completion of provider-owned progress listeners for ordered task cleanup.</summary>
public interface IMediaProviderListener
{
    /// <summary>Waits until the listener for the specified media task has stopped all local writes.</summary>
    Task WaitForCompletionAsync(MediaTask task, CancellationToken ct = default);
}
