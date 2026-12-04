namespace CreatorFlow.Core.Timeline;

/// <summary>The successfully created output of a timeline export.</summary>
public sealed record ExportResult
{
    /// <summary>Workspace-relative path of the completed MP4 file.</summary>
    public string OutputPath { get; init; } = "";
}
