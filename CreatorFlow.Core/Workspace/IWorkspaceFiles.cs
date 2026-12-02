namespace CreatorFlow.Core.Workspace;

/// <summary>
/// File operations scoped to one workspace (project) directory. All paths are
/// workspace-relative; implementations must guard against escaping the root
/// and must never leave partially-written files behind.
/// </summary>
public interface IWorkspaceFiles
{
    /// <summary>Absolute path of the workspace root this instance is bound to.</summary>
    string RootDirectory { get; }

    /// <summary>
    /// Lists one level of a directory. Returns the normalized directory and its
    /// entries. An empty <paramref name="path"/> lists the workspace root.
    /// </summary>
    Task<(string Directory, IReadOnlyList<WorkspaceEntry> Entries)> ListAsync(
        string path = "", CancellationToken ct = default);

    /// <summary>Reads a text file as UTF-8.</summary>
    Task<string> ReadTextAsync(string path, CancellationToken ct = default);

    /// <summary>Reads a file as raw bytes (for images, audio, video and other binary assets).</summary>
    Task<byte[]> ReadBytesAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// Writes binary content atomically (temp file + rename) with the same
    /// path/reparse-point guards as <see cref="WriteAsync"/>.
    /// </summary>
    Task WriteBytesAsync(string path, byte[] content, bool exclusive = false, CancellationToken ct = default);

    /// <summary>Reads and deserializes a JSON file. Throws on invalid JSON.</summary>
    Task<T> ReadJsonAsync<T>(string path, CancellationToken ct = default);

    /// <summary>
    /// Writes a whole file atomically (temp file + rename). When
    /// <paramref name="exclusive"/> is true, fails if the file already exists.
    /// </summary>
    Task WriteAsync(string path, string content, bool exclusive = false, CancellationToken ct = default);

    /// <summary>Serializes <paramref name="data"/> to JSON and writes it atomically.</summary>
    Task WriteJsonAsync<T>(string path, T data, bool exclusive = false, CancellationToken ct = default);

    /// <summary>
    /// Renames or moves an entry inside the workspace. Never overwrites an
    /// existing target.
    /// </summary>
    Task RenameAsync(string path, string target, CancellationToken ct = default);

    /// <summary>
    /// Deletes a file or an empty directory. Recursive deletion of a non-empty
    /// directory requires <paramref name="recursive"/> = true.
    /// </summary>
    Task RemoveAsync(string path, bool recursive = false, CancellationToken ct = default);

    /// <summary>Creates a directory. The parent directory must already exist.</summary>
    Task MkdirAsync(string path, CancellationToken ct = default);
}
