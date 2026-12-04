namespace CreatorFlow.Core.Timeline;

/// <summary>
/// The single video track and optional background-audio clip of one project,
/// persisted to <c>timeline.json</c> through <c>IWorkspaceFiles</c>.
/// </summary>
public sealed class TimelineDocument
{
    /// <summary>Image and video clip instances on the video track.</summary>
    public List<TimelineClip> VideoClips { get; set; } = [];

    /// <summary>Optional background-audio clip, starting at zero.</summary>
    public TimelineClip? AudioClip { get; set; }
}
