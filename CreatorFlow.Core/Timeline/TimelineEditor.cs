using CreatorFlow.Core.Media;

namespace CreatorFlow.Core.Timeline;

/// <summary>Probed asset data that can be committed to a freshly loaded timeline.</summary>
/// <param name="AssetPath">Workspace-relative source asset path.</param>
/// <param name="Kind">Validated asset kind.</param>
/// <param name="Duration">Probed video duration, or zero for image/audio assets.</param>
public sealed record TimelineAssetPreparation(string AssetPath, MediaAssetKind Kind, double Duration);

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
    public async Task<TimelineClip> AddAssetAsync(
        TimelineDocument document,
        string assetPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var preparation = await PrepareAssetAsync(assetPath, cancellationToken).ConfigureAwait(false);
        return CommitAsset(document, preparation);
    }

    /// <summary>Validates an asset and probes video duration without mutating a timeline document.</summary>
    public async Task<TimelineAssetPreparation> PrepareAssetAsync(
        string assetPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetPath);
        switch (MediaAssetTypes.GetKind(assetPath))
        {
            case MediaAssetKind.Image:
                return new TimelineAssetPreparation(assetPath, MediaAssetKind.Image, 0);
            case MediaAssetKind.Video:
                var absolutePath = _store.ResolveAssetPath(assetPath);
                var duration = await _probe.GetDurationAsync(absolutePath, cancellationToken).ConfigureAwait(false);
                return new TimelineAssetPreparation(assetPath, MediaAssetKind.Video, duration);
            case MediaAssetKind.Audio:
                return new TimelineAssetPreparation(assetPath, MediaAssetKind.Audio, 0);
            default:
                throw new ArgumentException(
                    $"Unsupported media asset extension: '{Path.GetExtension(assetPath)}'.",
                    nameof(assetPath));
        }
    }

    /// <summary>Commits a prepared asset to a freshly loaded document without further blocking I/O.</summary>
    public TimelineClip CommitAsset(TimelineDocument document, TimelineAssetPreparation preparation)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(preparation);
        return preparation.Kind switch
        {
            MediaAssetKind.Image => _store.AddImage(document, preparation.AssetPath),
            MediaAssetKind.Video => _store.AddVideo(document, preparation.AssetPath, preparation.Duration),
            MediaAssetKind.Audio => _store.SetAudio(document, preparation.AssetPath),
            _ => throw new ArgumentException("The prepared asset kind is unsupported.", nameof(preparation)),
        };
    }
}
