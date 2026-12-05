using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Timeline;

/// <summary>
/// Loads and saves a project's <c>timeline.json</c> and applies timeline edits
/// while keeping clip order and cumulative start times consistent.
/// </summary>
public sealed class TimelineStore
{
    private const string TimelineFileName = "timeline.json";
    private const double DefaultImageDuration = 4.0;
    private const double MinimumImageDuration = 0.1;
    private const double MaximumImageDuration = 60.0;
    private readonly IWorkspaceFiles _files;

    /// <summary>Binds the store to a project's file service.</summary>
    public TimelineStore(IWorkspaceFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = files;
    }

    /// <summary>
    /// Loads the timeline. Returns an empty document when <c>timeline.json</c>
    /// does not exist yet and propagates invalid JSON to the caller.
    /// </summary>
    public async Task<TimelineDocument> LoadAsync()
    {
        try
        {
            return await _files.ReadJsonAsync<TimelineDocument>(TimelineFileName).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return new TimelineDocument();
        }
    }

    /// <summary>Saves the whole timeline atomically.</summary>
    public Task SaveAsync(TimelineDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return _files.WriteJsonAsync(TimelineFileName, document);
    }

    /// <summary>Adds a four-second image clip at the end of the video track.</summary>
    public TimelineClip AddImage(TimelineDocument document, string assetPath)
    {
        ArgumentNullException.ThrowIfNull(document);
        ValidateAssetPath(assetPath, MediaAssetKind.Image);
        return AddVideoClip(document, assetPath, DefaultImageDuration);
    }

    /// <summary>Adds a video clip with its full probed duration at the end of the video track.</summary>
    public TimelineClip AddVideo(TimelineDocument document, string assetPath, double duration)
    {
        ArgumentNullException.ThrowIfNull(document);
        ValidateAssetPath(assetPath, MediaAssetKind.Video);
        if (!double.IsFinite(duration) || duration <= 0)
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "Video duration must be positive and finite.");

        return AddVideoClip(document, assetPath, duration);
    }

    /// <summary>Replaces the optional background-audio clip and returns the new instance.</summary>
    public TimelineClip SetAudio(TimelineDocument document, string assetPath)
    {
        ArgumentNullException.ThrowIfNull(document);
        ValidateAssetPath(assetPath, MediaAssetKind.Audio);
        var clip = new TimelineClip { AssetPath = assetPath };
        document.AudioClip = clip;
        return clip;
    }

    /// <summary>Removes a video clip instance or the background-audio clip with the given id.</summary>
    public void RemoveClip(TimelineDocument document, string clipId)
    {
        ArgumentNullException.ThrowIfNull(document);
        var clip = document.VideoClips.FirstOrDefault(c => c.Id == clipId);
        if (clip is not null)
        {
            document.VideoClips.Remove(clip);
            RecalculateStarts(document);
            return;
        }

        if (document.AudioClip?.Id == clipId)
            document.AudioClip = null;
    }

    /// <summary>Moves a video clip to a zero-based target position and recalculates the track.</summary>
    public void MoveClip(TimelineDocument document, string clipId, int newOrder)
    {
        ArgumentNullException.ThrowIfNull(document);
        var clip = document.VideoClips.FirstOrDefault(c => c.Id == clipId)
            ?? throw new ArgumentException($"Clip '{clipId}' not found.", nameof(clipId));
        if (newOrder < 0 || newOrder >= document.VideoClips.Count)
            throw new ArgumentOutOfRangeException(nameof(newOrder));

        document.VideoClips.Remove(clip);
        document.VideoClips.Insert(newOrder, clip);
        for (var index = 0; index < document.VideoClips.Count; index++)
            document.VideoClips[index].Order = index;
        RecalculateStarts(document);
    }

    /// <summary>Changes an image clip's duration to a finite value from 0.1 through 60 seconds.</summary>
    public void SetImageDuration(TimelineDocument document, string clipId, double duration)
    {
        ArgumentNullException.ThrowIfNull(document);
        var clip = document.VideoClips.FirstOrDefault(c => c.Id == clipId)
            ?? throw new ArgumentException($"Clip '{clipId}' not found.", nameof(clipId));
        if (MediaAssetTypes.GetKind(clip.AssetPath) != MediaAssetKind.Image)
            throw new ArgumentException("Only image clips have a configurable duration.", nameof(clipId));
        if (!double.IsFinite(duration) || duration < MinimumImageDuration || duration > MaximumImageDuration)
        {
            throw new ArgumentOutOfRangeException(
                nameof(duration), duration, "Image duration must be between 0.1 and 60 seconds.");
        }

        clip.Duration = duration;
        RecalculateStarts(document);
    }

    /// <summary>Sorts the video track by order and assigns contiguous order/start values from zero.</summary>
    public void RecalculateStarts(TimelineDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var ordered = document.VideoClips.OrderBy(c => c.Order).ToList();
        document.VideoClips.Clear();
        document.VideoClips.AddRange(ordered);

        var start = 0.0;
        for (var index = 0; index < document.VideoClips.Count; index++)
        {
            var clip = document.VideoClips[index];
            clip.Order = index;
            clip.Start = start;
            start += clip.Duration;
        }
    }

    internal string ResolveAssetPath(string assetPath) =>
        WorkspacePaths.ResolveWithinNoReparsePoints(_files.RootDirectory, assetPath);

    private TimelineClip AddVideoClip(TimelineDocument document, string assetPath, double duration)
    {
        var clip = new TimelineClip
        {
            AssetPath = assetPath,
            Duration = duration,
            Order = document.VideoClips.Count,
        };
        document.VideoClips.Add(clip);
        RecalculateStarts(document);
        return clip;
    }

    private void ValidateAssetPath(string assetPath, MediaAssetKind expectedKind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetPath);
        WorkspacePaths.ResolveWithin(_files.RootDirectory, assetPath);
        if (MediaAssetTypes.GetKind(assetPath) != expectedKind)
            throw new ArgumentException($"Expected a {expectedKind.ToString().ToLowerInvariant()} asset.", nameof(assetPath));
    }
}
