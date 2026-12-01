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

        var rootFull = Path.GetFullPath(root);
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
}
