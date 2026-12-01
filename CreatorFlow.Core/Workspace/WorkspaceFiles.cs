using System.Text.Json;

namespace CreatorFlow.Core.Workspace;

/// <summary>
/// Default <see cref="IWorkspaceFiles"/> implementation on the local file system.
/// All paths are validated against the project root (contract C3); writes are
/// atomic (tmp + rename, contract C2); exclusive creates use FileMode.CreateNew.
/// </summary>
public sealed class WorkspaceFiles : IWorkspaceFiles
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _rootPrefix;
    private readonly StringComparison _pathComparison;

    public WorkspaceFiles(string root)
    {
        Root = Path.GetFullPath(root);
        _rootPrefix = Root.EndsWith(Path.DirectorySeparatorChar)
            ? Root
            : Root + Path.DirectorySeparatorChar;
        _pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
    }

    /// <inheritdoc />
    public string Root { get; }

    /// <inheritdoc />
    public Task<IReadOnlyList<WorkspaceEntry>> List(string path = "", CancellationToken ct = default)
    {
        var full = Resolve(path);
        if (!Directory.Exists(full))
            throw new DirectoryNotFoundException(full);

        var entries = new List<WorkspaceEntry>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(full))
        {
            var name = Path.GetFileName(entry);
            if (Directory.Exists(entry))
            {
                entries.Add(new WorkspaceEntry(name, Relative(entry), WorkspaceEntryType.Directory, null));
            }
            else
            {
                var info = new FileInfo(entry);
                entries.Add(new WorkspaceEntry(name, Relative(entry), WorkspaceEntryType.File, info.Length));
            }
        }

        IReadOnlyList<WorkspaceEntry> result = entries
            .OrderByDescending(e => e.Type == WorkspaceEntryType.Directory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return Task.FromResult(result);
    }

    /// <inheritdoc />
    public Task<byte[]> Read(string path, CancellationToken ct = default) =>
        File.ReadAllBytesAsync(Resolve(path), ct);

    /// <inheritdoc />
    public Task<string> ReadText(string path, CancellationToken ct = default) =>
        File.ReadAllTextAsync(Resolve(path), ct);

    /// <inheritdoc />
    public async Task<T?> ReadJson<T>(string path, CancellationToken ct = default)
    {
        var text = await ReadText(path, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(text);
    }

    /// <inheritdoc />
    public Task Write(string path, byte[] content, bool exclusive = false, CancellationToken ct = default)
    {
        var full = Resolve(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        return WriteAtomic(full, content, exclusive, ct);
    }

    /// <inheritdoc />
    public Task WriteText(string path, string content, bool exclusive = false, CancellationToken ct = default)
    {
        var full = Resolve(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        return WriteAtomic(full, content, exclusive, ct);
    }

    /// <inheritdoc />
    public Task WriteJson<T>(string path, T data, bool exclusive = false, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(data, JsonOptions);
        return WriteText(path, json, exclusive, ct);
    }

    /// <inheritdoc />
    public Task Rename(string path, string target, CancellationToken ct = default)
    {
        var source = Resolve(path);
        var destination = Resolve(target);
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException($"Target already exists: {target}");

        if (Directory.Exists(source))
            Directory.Move(source, destination);
        else
            File.Move(source, destination);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task Remove(string path, bool recursive = false, CancellationToken ct = default)
    {
        var full = Resolve(path);
        if (Directory.Exists(full))
            Directory.Delete(full, recursive);
        else if (File.Exists(full))
            File.Delete(full);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task Mkdir(string path, CancellationToken ct = default)
    {
        var full = Resolve(path);
        var parent = Path.GetDirectoryName(full);
        if (parent is null || !Directory.Exists(parent))
            throw new DirectoryNotFoundException($"Parent directory does not exist: {parent}");
        Directory.CreateDirectory(full);
        return Task.CompletedTask;
    }

    private static async Task WriteAtomic(string full, byte[] content, bool exclusive, CancellationToken ct)
    {
        if (exclusive)
        {
            await using var stream = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await stream.WriteAsync(content, ct).ConfigureAwait(false);
            return;
        }

        var tmp = full + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(tmp, content, ct).ConfigureAwait(false);
            File.Move(tmp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    private static Task WriteAtomic(string full, string content, bool exclusive, CancellationToken ct) =>
        WriteAtomic(full, System.Text.Encoding.UTF8.GetBytes(content), exclusive, ct);

    private string Resolve(string path)
    {
        if (path is null) throw new ArgumentNullException(nameof(path));
        if (Path.IsPathRooted(path))
            throw new ArgumentException($"Absolute paths are not allowed: {path}", nameof(path));
        if (path.Split('/', '\\').Any(segment => segment == ".."))
            throw new ArgumentException($"Path must not contain '..': {path}", nameof(path));

        var full = Path.GetFullPath(Path.Combine(Root, path));
        if (full != Root && !full.StartsWith(_rootPrefix, _pathComparison))
            throw new ArgumentException($"Path escapes the workspace root: {path}", nameof(path));
        return full;
    }

    private string Relative(string fullPath) =>
        Path.GetRelativePath(Root, fullPath).Replace(Path.DirectorySeparatorChar, '/');
}
