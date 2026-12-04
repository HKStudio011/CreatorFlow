namespace CreatorFlow.Core.Timeline;

/// <summary>
/// One image, video, or background-audio instance on a project timeline.
/// The asset kind is inferred from <see cref="AssetPath"/>.
/// </summary>
public sealed class TimelineClip
{
    /// <summary>Stable clip-instance identifier (GUID string).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Workspace-relative path of the source asset.</summary>
    public string AssetPath { get; set; } = "";

    /// <summary>Clip duration in seconds. Background audio does not use this value.</summary>
    public double Duration { get; set; }

    /// <summary>Zero-based position on the clip's track.</summary>
    public int Order { get; set; }

    /// <summary>Start time in seconds, calculated from preceding video clips.</summary>
    public double Start { get; set; }
}
