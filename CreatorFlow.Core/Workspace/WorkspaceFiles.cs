using System.Text.Json;

namespace CreatorFlow.Core.Workspace;

/// <summary>
/// <see cref="IWorkspaceFiles"/> implementation bound to one workspace root.
/// Writes are atomic (temp file + rename) and every path is guarded by
/// <see cref="WorkspacePaths.ResolveWithin"/>.
/// </summary>
public sealed class WorkspaceFiles : IWorkspaceFiles
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>Binds the service to an existing or new workspace root.</summary>
    public WorkspaceFiles(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        RootDirectory = WorkspacePaths.ResolveWithin(rootDirectory, "");
    }

    /// <inheritdoc />
    public string RootDirectory { get; }

    private string Resolve(string path)
    {
        var full = WorkspacePaths.ResolveWithin(RootDirectory, path);
        EnsureNoReparsePoints(full);
        return full;
    }

    /// <summary>Rejects operations that would target the workspace root itself (except listing).</summary>
    private void EnsureNotRoot(string fullPath)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (fullPath.Equals(RootDirectory, comparison))
            throw new ArgumentException("This operation is not allowed on the workspace root itself.");
    }

    /// <summary>
    /// Blocks symlink/junction escapes: any reparse point on the path from the
    /// workspace root to the target is rejected (FR-005 containment).
    /// </summary>
    private void EnsureNoReparsePoints(string fullPath)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var current = fullPath;
        while (!current.Equals(RootDirectory, comparison))
        {
            if ((Directory.Exists(current) || File.Exists(current))
                && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new ArgumentException(
                    $"Reparse points (symlink/junction) are not allowed inside the workspace: '{current}'.");
            }

            var parent = Path.GetDirectoryName(current);
            if (parent is null || parent.Length < RootDirectory.Length)
                break;
            current = parent;
        }
    }

    private string Relativize(string fullPath) =>
        Path.GetRelativePath(RootDirectory, fullPath).Replace('\\', '/');

    /// <inheritdoc />
    public Task<(string Directory, IReadOnlyList<WorkspaceEntry> Entries)> ListAsync(
        string path = "", CancellationToken ct = default)
    {
        var full = Resolve(path);
        if (!Directory.Exists(full))
            throw new DirectoryNotFoundException($"Workspace directory not found: '{path}'.");

        var entries = new List<WorkspaceEntry>();
        foreach (var dir in Directory.EnumerateDirectories(full))
            entries.Add(new WorkspaceEntry(Path.GetFileName(dir), Relativize(dir), WorkspaceEntryType.Directory));
        foreach (var file in Directory.EnumerateFiles(full))
            entries.Add(new WorkspaceEntry(Path.GetFileName(file), Relativize(file), WorkspaceEntryType.File));

        return Task.FromResult<(string, IReadOnlyList<WorkspaceEntry>)>((full, entries));
    }

    /// <inheritdoc />
    public Task<string> ReadTextAsync(string path, CancellationToken ct = default) =>
        File.ReadAllTextAsync(Resolve(path), ct);

    /// <inheritdoc />
    public Task<byte[]> ReadBytesAsync(string path, CancellationToken ct = default) =>
        File.ReadAllBytesAsync(Resolve(path), ct);

    /// <inheritdoc />
    public async Task WriteBytesAsync(string path, byte[] content, bool exclusive = false, CancellationToken ct = default)
    {
        var full = Resolve(path);
        EnsureNotRoot(full);

        var directory = Path.GetDirectoryName(full)
            ?? throw new InvalidOperationException("Cannot write to the workspace root itself.");
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"Parent directory does not exist: '{directory}'.");

        if (exclusive && File.Exists(full))
            throw new IOException($"File already exists: '{path}'.");

        var tempPath = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(tempPath, content, ct).ConfigureAwait(false);
            File.Move(tempPath, full, overwrite: !exclusive);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    /// <inheritdoc />
    public async Task<T> ReadJsonAsync<T>(string path, CancellationToken ct = default)
    {
        var json = await ReadTextAsync(path, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(json, JsonOptions)
            ?? throw new JsonException($"JSON file '{path}' is empty.");
    }

    /// <inheritdoc />
    public Task WriteAsync(string path, string content, bool exclusive = false, CancellationToken ct = default)
    {
        var full = Resolve(path);
        EnsureNotRoot(full);

        var directory = Path.GetDirectoryName(full)
            ?? throw new InvalidOperationException("Cannot write to the workspace root itself.");
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"Parent directory does not exist: '{directory}'.");

        return WriteAtomicallyAsync(full, path, content, exclusive, ct);
    }

    /// <inheritdoc />
    public Task WriteJsonAsync<T>(string path, T data, bool exclusive = false, CancellationToken ct = default) =>
        WriteAsync(path, JsonSerializer.Serialize(data, JsonOptions), exclusive, ct);

    private static async Task WriteAtomicallyAsync(
        string fullPath, string relativePath, string content, bool exclusive, CancellationToken ct)
    {
        if (exclusive && File.Exists(fullPath))
            throw new IOException($"File already exists: '{relativePath}'.");

        var tempPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tempPath, content, ct).ConfigureAwait(false);
            // overwrite: false for exclusive so a racing create still fails.
            File.Move(tempPath, fullPath, overwrite: !exclusive);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    /// <inheritdoc />
    public Task RenameAsync(string path, string target, CancellationToken ct = default)
    {
        var source = Resolve(path);
        var destination = Resolve(target);
        EnsureNotRoot(source);
        EnsureNotRoot(destination);

        if (File.Exists(source))
        {
            // File.Move with overwrite: false throws IOException when target exists.
            File.Move(source, destination, overwrite: false);
        }
        else if (Directory.Exists(source))
        {
            if (File.Exists(destination) || Directory.Exists(destination))
                throw new IOException($"Rename target already exists: '{target}'.");
            Directory.Move(source, destination);
        }
        else
        {
            throw new FileNotFoundException($"Workspace entry not found: '{path}'.");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RemoveAsync(string path, bool recursive = false, CancellationToken ct = default)
    {
        var full = Resolve(path);
        EnsureNotRoot(full);
        if (File.Exists(full))
        {
            File.Delete(full);
        }
        else if (Directory.Exists(full))
        {
            // Directory.Delete(false) throws IOException when the directory is not empty.
            Directory.Delete(full, recursive);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task MkdirAsync(string path, CancellationToken ct = default)
    {
        var full = Resolve(path);
        EnsureNotRoot(full);
        var parent = Path.GetDirectoryName(full);
        if (parent is null || !Directory.Exists(parent))
            throw new DirectoryNotFoundException($"Parent directory does not exist: '{parent}'.");

        Directory.CreateDirectory(full);
        return Task.CompletedTask;
    }
}
