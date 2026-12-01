namespace CreatorFlow.Core.Workspace;

/// <summary>
/// File service scoped to ONE project directory. Every path parameter is relative
/// to that project root; absolute paths, ".." segments and any path that would
/// escape the root are rejected (contract C3).
/// All writes are ATOMIC (tmp file + rename on the same volume); exclusive creates
/// use OS-level CreateNew (contract C2). Modules must not do their own file IO
/// inside a workspace (contract C1).
/// </summary>
public interface IWorkspaceFiles
{
    /// <summary>Absolute path of the project root this service is scoped to.</summary>
    string Root { get; }

    /// <summary>Lists one level of a directory ("" = project root).</summary>
    Task<IReadOnlyList<WorkspaceEntry>> List(string path = "", CancellationToken ct = default);

    /// <summary>Reads a file as bytes.</summary>
    Task<byte[]> Read(string path, CancellationToken ct = default);

    /// <summary>Reads a file as UTF-8 text.</summary>
    Task<string> ReadText(string path, CancellationToken ct = default);

    /// <summary>Reads and parses a JSON file (no schema validation).</summary>
    Task<T?> ReadJson<T>(string path, CancellationToken ct = default);

    /// <summary>Atomically writes bytes. exclusive=true fails if the file exists.</summary>
    Task Write(string path, byte[] content, bool exclusive = false, CancellationToken ct = default);

    /// <summary>Atomically writes UTF-8 text. exclusive=true fails if the file exists.</summary>
    Task WriteText(string path, string content, bool exclusive = false, CancellationToken ct = default);

    /// <summary>Atomically writes indented JSON. exclusive=true fails if the file exists.</summary>
    Task WriteJson<T>(string path, T data, bool exclusive = false, CancellationToken ct = default);

    /// <summary>Renames/moves a file or directory inside the workspace. Fails if target exists.</summary>
    Task Rename(string path, string target, CancellationToken ct = default);

    /// <summary>Deletes a file or empty directory; recursive=true deletes a directory tree.</summary>
    Task Remove(string path, bool recursive = false, CancellationToken ct = default);

    /// <summary>Creates a directory (its parent must already exist).</summary>
    Task Mkdir(string path, CancellationToken ct = default);
}
