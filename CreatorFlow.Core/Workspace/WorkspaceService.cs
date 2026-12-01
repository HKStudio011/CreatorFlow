namespace CreatorFlow.Core.Workspace;

/// <summary>
/// Creates, opens and lists projects. A project is one directory under the
/// workspaces root (contract C5: validated name, no overwrite on duplicates).
/// </summary>
public sealed class WorkspaceService
{
    private static readonly char[] InvalidNameChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];
    private readonly string _root;

    public WorkspaceService(string workspacesRoot)
    {
        _root = Path.GetFullPath(workspacesRoot);
        Directory.CreateDirectory(_root);
    }

    /// <summary>Workspaces root all projects live under.</summary>
    public string Root => _root;

    /// <summary>Names of projects (subdirectories) in the workspaces root.</summary>
    public IReadOnlyList<string> ListProjects() =>
        Directory.EnumerateDirectories(_root)
            .Select(Path.GetFileName)
            .Where(name => name is not null)
            .Cast<string>()
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Creates a new project directory and returns its file service.</summary>
    /// <exception cref="ArgumentException">Invalid project name.</exception>
    /// <exception cref="InvalidOperationException">A project with the same name already exists.</exception>
    public IWorkspaceFiles CreateProject(string name)
    {
        ValidateName(name);
        var full = Path.Combine(_root, name);
        if (Directory.Exists(full))
            throw new InvalidOperationException($"Project '{name}' already exists.");

        Directory.CreateDirectory(full);
        return new WorkspaceFiles(full);
    }

    /// <summary>Opens an existing project. Throws if the directory does not exist.</summary>
    public IWorkspaceFiles OpenProject(string name)
    {
        ValidateName(name);
        var full = Path.Combine(_root, name);
        if (!Directory.Exists(full))
            throw new DirectoryNotFoundException($"Project '{name}' does not exist: {full}");
        return new WorkspaceFiles(full);
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Project name must not be empty.", nameof(name));
        if (name.Length > 100)
            throw new ArgumentException("Project name is too long (max 100 chars).", nameof(name));
        if (name.EndsWith('.') || name.EndsWith(' '))
            throw new ArgumentException("Project name must not end with a dot or space.", nameof(name));
        if (name.IndexOfAny(InvalidNameChars) >= 0 || name.Any(char.IsControl))
            throw new ArgumentException($"Project name contains invalid characters: {name}", nameof(name));
    }
}
