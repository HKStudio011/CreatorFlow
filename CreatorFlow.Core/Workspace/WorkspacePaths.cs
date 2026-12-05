namespace CreatorFlow.Core.Workspace;

/// <summary>
/// Resolves the workspace root and guards relative paths so no operation can
/// escape the workspace directory.
/// </summary>
public static class WorkspacePaths
{
    /// <summary>
    /// Root used by the packaged app: <c>%AppData%/CreatorFlow/workspaces</c>.
    /// </summary>
    public static string GetDefaultRoot() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "CreatorFlow",
            "workspaces");

    /// <summary>
    /// Root used during development: <c>&lt;repo&gt;/data/workspaces</c>.
    /// </summary>
    public static string GetDevRoot(string repositoryRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        return Path.Combine(repositoryRoot, "data", "workspaces");
    }

    /// <summary>
    /// Resolves a workspace-relative path to an absolute path, rejecting rooted
    /// paths and anything that would escape <paramref name="root"/>.
    /// Empty string resolves to <paramref name="root"/> itself.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="relativePath"/> is rooted or escapes the root.
    /// </exception>
    public static string ResolveWithin(string root, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);

        if (Path.IsPathRooted(relativePath))
            throw new ArgumentException(
                $"Workspace paths must be relative, got '{relativePath}'.",
                nameof(relativePath));

        // FR-005: reject ".." segments outright (before canonicalization).
        var segments = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Contains(".."))
            throw new ArgumentException(
                $"Path '{relativePath}' escapes the workspace root.",
                nameof(relativePath));

        var rootFull = NormalizeRoot(root);
        var full = Path.GetFullPath(Path.Combine(rootFull, relativePath));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (full.Equals(rootFull, comparison))
            return full;

        if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, comparison))
            throw new ArgumentException(
                $"Path '{relativePath}' escapes the workspace root.",
                nameof(relativePath));

        return full;
    }

    /// <summary>
    /// Resolves a workspace-relative path and rejects any existing reparse point
    /// from the target leaf up to (but excluding) the workspace root.
    /// </summary>
    internal static string ResolveWithinNoReparsePoints(string root, string relativePath)
    {
        var rootFull = NormalizeRoot(root);
        var fullPath = ResolveWithin(rootFull, relativePath);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var current = fullPath;
        while (!current.Equals(rootFull, comparison))
        {
            if ((Directory.Exists(current) || File.Exists(current))
                && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new ArgumentException(
                    $"Reparse points (symlink/junction) are not allowed inside the workspace: '{current}'.");
            }

            var parent = Path.GetDirectoryName(current);
            if (parent is null || parent.Length < rootFull.Length)
                break;
            current = parent;
        }

        return fullPath;
    }

    /// <summary>
    /// Normalizes a root path: full path with any trailing directory separator
    /// removed (except when the root itself is a volume root like <c>C:\</c>).
    /// </summary>
    private static string NormalizeRoot(string root)
    {
        var full = Path.GetFullPath(root);
        while (full.Length > 1
            && (full.EndsWith(Path.DirectorySeparatorChar) || full.EndsWith(Path.AltDirectorySeparatorChar))
            && !full.Equals(Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase))
        {
            full = full[..^1];
        }

        return full;
    }

    /// <summary>
    /// Walks up from <paramref name="startPath"/> looking for the repository root
    /// (the directory containing <c>CreatorFlow.slnx</c>). Returns null when not found.
    /// Used by hosts to pick the development workspace root.
    /// </summary>
    public static string? FindRepositoryRoot(string startPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(startPath);

        var current = new DirectoryInfo(Path.GetFullPath(startPath));
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "CreatorFlow.slnx")))
                return current.FullName;
            current = current.Parent;
        }

        return null;
    }
}
