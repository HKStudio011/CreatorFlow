using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.ExternalMcp;

/// <summary>Restricts generic external file access to bounded content and non-control records.</summary>
public static class ExternalWorkspaceFilePolicy
{
    private const int MaximumReadBytes = 65_536;
    private static readonly string[] ProtectedDirectories =
    [
        "automations",
        "skills",
        "agents",
        "delegations",
        "storyboards",
        "externalTasks",
        "mediaTasks",
        "mcpCalls",
        "mcpServerCalls",
        "assets/workflows",
        "assets/.staging",
    ];

    /// <summary>Rejects generic writes to canvas and records owned by dedicated services.</summary>
    public static void ValidateGenericWrite(IWorkspaceFiles files, string path)
    {
        ArgumentNullException.ThrowIfNull(files);
        var fullPath = WorkspacePaths.ResolveWithinNoReparsePoints(files.RootDirectory, path);
        var relativePath = Path.GetRelativePath(files.RootDirectory, fullPath).Replace('\\', '/');
        if (relativePath.Equals("canvas.json", StringComparison.OrdinalIgnoreCase) ||
            relativePath.Equals("timeline.json", StringComparison.OrdinalIgnoreCase) ||
            ProtectedDirectories.Any(directory =>
                relativePath.Equals(directory, StringComparison.OrdinalIgnoreCase) ||
                relativePath.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("External generic writes cannot modify control records.", nameof(path));
        }
    }

    /// <summary>Reads at most 65,537 bytes and returns UTF-8 text only when the content fits 65,536 bytes.</summary>
    public static Task<string> ReadBoundedTextAsync(
        IWorkspaceFiles files,
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files is not WorkspaceFiles workspaceFiles)
            throw new ArgumentException("External bounded reads require guarded workspace files.", nameof(files));
        return workspaceFiles.ReadTextBoundedAsync(path, MaximumReadBytes, cancellationToken);
    }
}
