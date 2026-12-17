using System.Text.Json;
using CreatorFlow.PluginSdk;

namespace CreatorFlow.Core.Workspace;

/// <summary>
/// <see cref="IWorkspaceFiles"/> implementation bound to one workspace root.
/// Writes are atomic (temp file + rename) and every path is guarded by
/// <see cref="WorkspacePaths.ResolveWithin"/>.
/// </summary>
public sealed class WorkspaceFiles : IWorkspaceFiles, ITextFileReader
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

    private string Resolve(string path) =>
        WorkspacePaths.ResolveWithinNoReparsePoints(RootDirectory, path);

    /// <summary>Rejects operations that would target the workspace root itself (except listing).</summary>
    private void EnsureNotRoot(string fullPath)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (fullPath.Equals(RootDirectory, comparison))
            throw new ArgumentException("This operation is not allowed on the workspace root itself.");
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
    public async Task<string> ReadTextAsync(string path, CancellationToken ct = default)
    {
        await using var stream = await OpenReadAsync(path, ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    internal async Task<string> ReadTextBoundedAsync(string path, int maximumBytes, CancellationToken ct)
    {
        await using var stream = await OpenReadAsync(path, ct).ConfigureAwait(false);
        var buffer = new byte[maximumBytes + 1];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }

        if (total > maximumBytes)
            throw new InvalidDataException("External file reads are limited to 65,536 bytes.");
        await using var bounded = new MemoryStream(buffer, 0, total, writable: false);
        using var reader = new StreamReader(bounded);
        return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<byte[]> ReadBytesAsync(string path, CancellationToken ct = default)
    {
        await using var stream = await OpenReadAsync(path, ct).ConfigureAwait(false);
        using var buffer = stream.Length <= int.MaxValue
            ? new MemoryStream((int)stream.Length)
            : new MemoryStream();
        await stream.CopyToAsync(buffer, ct).ConfigureAwait(false);
        return buffer.ToArray();
    }

    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(string path, CancellationToken ct = default)
    {
        const int maximumAttempts = 50;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var fullPath = Resolve(path);
                return new FileStream(
                    fullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (Exception error) when (
                OperatingSystem.IsWindows()
                && error is IOException or UnauthorizedAccessException
                && attempt < maximumAttempts)
            {
                // ReplaceFile can briefly hide a destination from a new opener.
                await Task.Delay(1, ct).ConfigureAwait(false);
            }
        }
    }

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
            MoveAtomically(tempPath, full, exclusive);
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
            MoveAtomically(tempPath, fullPath, exclusive);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    private static void MoveAtomically(string tempPath, string fullPath, bool exclusive)
    {
        if (!exclusive && OperatingSystem.IsWindows() && File.Exists(fullPath))
        {
            // ReplaceFile preserves atomic replacement while delete-shared readers are open.
            File.Replace(tempPath, fullPath, destinationBackupFileName: null);
            return;
        }

        File.Move(tempPath, fullPath, overwrite: !exclusive);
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
