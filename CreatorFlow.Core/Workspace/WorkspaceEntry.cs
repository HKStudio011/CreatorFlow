namespace CreatorFlow.Core.Workspace;

/// <summary>Type of a workspace entry (file or directory).</summary>
public enum WorkspaceEntryType
{
    File,
    Directory,
}

/// <summary>One entry in a workspace directory listing.</summary>
/// <param name="Name">File or directory name (no path).</param>
/// <param name="Path">Path relative to the workspace root.</param>
/// <param name="Type">File or directory.</param>
/// <param name="Size">Size in bytes for files; null for directories.</param>
public sealed record WorkspaceEntry(
    string Name,
    string Path,
    WorkspaceEntryType Type,
    long? Size);
