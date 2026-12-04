using CreatorFlow.Core.Media;

namespace CreatorFlow.Core.Timeline;

/// <summary>
/// Adds assets to a timeline, probing video durations before any document mutation.
/// </summary>
public sealed class TimelineEditor
{
    private readonly TimelineStore _store;
    private readonly IMediaProbe _probe;

    /// <summary>Binds timeline edits to a store and media metadata probe.</summary>
    public TimelineEditor(TimelineStore store, IMediaProbe probe)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(probe);
        _store = store;
        _probe = probe;
    }

    /// <summary>
    /// Adds an image or video to the video track, or replaces the background-audio clip.
    /// Images use four seconds; videos use their full probed duration. Unsupported assets
    /// and probe failures leave <paramref name="document"/> unchanged.
    /// </summary>
    public async Task<TimelineClip> AddAssetAsync(TimelineDocument document, string assetPath)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(assetPath);

        switch (MediaAssetTypes.GetKind(assetPath))
        {
            case MediaAssetKind.Image:
                return _store.AddImage(document, assetPath);
            case MediaAssetKind.Video:
                var absolutePath = _store.ResolveAssetPath(assetPath);
                var duration = await _probe.GetDurationAsync(absolutePath).ConfigureAwait(false);
                return _store.AddVideo(document, assetPath, duration);
            case MediaAssetKind.Audio:
                return _store.SetAudio(document, assetPath);
            default:
                throw new ArgumentException(
                    $"Unsupported media asset extension: '{Path.GetExtension(assetPath)}'.",
                    nameof(assetPath));
        }
    }
}
