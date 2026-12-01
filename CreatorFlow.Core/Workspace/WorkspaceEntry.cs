namespace CreatorFlow.Core.Workspace;

/// <summary>Kind of an entry inside a workspace directory.</summary>
public enum WorkspaceEntryType
{
    /// <summary>A regular file.</summary>
    File,

    /// <summary>A directory.</summary>
    Directory,
}

/// <summary>
/// One entry returned when listing a workspace directory.
/// </summary>
/// <param name="Name">File or directory name (no path separators).</param>
/// <param name="Path">Relative path inside the workspace (uses '/').</param>
/// <param name="Type">Whether the entry is a file or a directory.</param>
public sealed record WorkspaceEntry(string Name, string Path, WorkspaceEntryType Type);
