namespace CreatorFlow.Core.Timeline;

/// <summary>Media kinds supported by the timeline.</summary>
public enum MediaAssetKind
{
    /// <summary>Still image shown for a configurable duration.</summary>
    Image,

    /// <summary>Video clip using the full source duration.</summary>
    Video,

    /// <summary>Background-audio asset.</summary>
    Audio,

    /// <summary>Missing or unsupported asset extension.</summary>
    Unknown,
}

/// <summary>Maps asset paths to the timeline's extension allowlist.</summary>
public static class MediaAssetTypes
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp",
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".mov", ".mkv",
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".ogg", ".m4a", ".flac",
    };

    /// <summary>
    /// Returns the supported media kind for <paramref name="path"/>, using an
    /// ordinal case-insensitive extension comparison, or <see cref="MediaAssetKind.Unknown"/>.
    /// </summary>
    public static MediaAssetKind GetKind(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return MediaAssetKind.Unknown;

        var extension = Path.GetExtension(path);
        if (ImageExtensions.Contains(extension))
            return MediaAssetKind.Image;
        if (VideoExtensions.Contains(extension))
            return MediaAssetKind.Video;
        if (AudioExtensions.Contains(extension))
            return MediaAssetKind.Audio;
        return MediaAssetKind.Unknown;
    }
}
