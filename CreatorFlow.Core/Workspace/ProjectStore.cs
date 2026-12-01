namespace CreatorFlow.Core.Workspace;

/// <summary>
/// Creates, lists, and opens projects inside a workspace root. A project is a
/// directory initialized with an empty <c>canvas.json</c>.
/// </summary>
public sealed class ProjectStore
{
    private static readonly char[] InvalidNameChars = ['/', '\\', ':', '*', '?', '"', '<', '>', '|'];

    /// <summary>Binds the store to a workspace root (created on first use).</summary>
    public ProjectStore(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        RootDirectory = Path.GetFullPath(rootDirectory);
    }

    /// <summary>Absolute path of the workspace root.</summary>
    public string RootDirectory { get; }

    /// <summary>Lists all projects (directories) in the workspace, sorted by name.</summary>
    public IReadOnlyList<ProjectInfo> ListProjects()
    {
        if (!Directory.Exists(RootDirectory))
            return [];

        return Directory.EnumerateDirectories(RootDirectory)
            .Select(dir => new ProjectInfo(Path.GetFileName(dir), dir))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Creates a project directory and initializes an empty <c>canvas.json</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The name is empty, is "."/"..", has a trailing dot/space, or contains invalid characters.</exception>
    /// <exception cref="IOException">A project with the same name already exists.</exception>
    public async Task<ProjectInfo> CreateProjectAsync(string name)
    {
        var directory = ResolveProjectDirectory(name);

        if (Directory.Exists(directory))
            throw new IOException($"Project '{name}' already exists.");

        Directory.CreateDirectory(directory);
        var files = new WorkspaceFiles(directory);
        await files.WriteJsonAsync("canvas.json", new { nodes = Array.Empty<object>(), edges = Array.Empty<object>() }, exclusive: true)
            .ConfigureAwait(false);

        return new ProjectInfo(name.Trim(), directory);
    }

    /// <summary>Opens an existing project and returns its file service.</summary>
    public WorkspaceFiles OpenProject(string name)
    {
        var directory = ResolveProjectDirectory(name);
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"Project '{name}' not found.");

        return new WorkspaceFiles(directory);
    }

    /// <summary>
    /// Resolves a project name to its directory and guarantees the result is a
    /// DIRECT child of the workspace root (blocks "."/".." and any escape).
    /// </summary>
    private string ResolveProjectDirectory(string name)
    {
        ValidateName(name);
        var directory = Path.GetFullPath(Path.Combine(RootDirectory, name.Trim()));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var parent = Path.GetDirectoryName(directory);
        if (!string.Equals(parent, RootDirectory, comparison))
            throw new ArgumentException($"Project name '{name}' is not a direct child of the workspace root.", nameof(name));

        return directory;
    }

    private static void ValidateName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var trimmed = name.Trim();
        if (trimmed is "." or "..")
            throw new ArgumentException($"Project name '{name}' is not allowed.", nameof(name));

        if (name.EndsWith('.') || name.EndsWith(' '))
            throw new ArgumentException(
                $"Project name '{name}' must not end with a dot or a space (Windows-unsafe).",
                nameof(name));

        if (name.IndexOfAny(InvalidNameChars) >= 0)
            throw new ArgumentException(
                $"Project name '{name}' contains invalid characters ( / \\ : * ? \" < > | ).",
                nameof(name));
    }
}
