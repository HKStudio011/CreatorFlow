namespace CreatorFlow.PluginSdk;

/// <summary>Provides guarded workspace file operations with a 65,536-byte UTF-8 text limit.</summary>
public interface IPluginWorkspace : ITextFileReader
{
    /// <summary>Reads a workspace text file, rejecting content over 65,536 UTF-8 bytes.</summary>
    /// <param name="path">The workspace-relative file path.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The bounded UTF-8 text content.</returns>
    Task<string> ReadTextAsync(string path, CancellationToken ct = default);

    /// <summary>Writes workspace text, rejecting content over 65,536 UTF-8 bytes.</summary>
    /// <param name="path">The workspace-relative file path.</param>
    /// <param name="content">The UTF-8 text content to write.</param>
    /// <param name="ct">The cancellation token.</param>
    Task WriteTextAsync(string path, string content, CancellationToken ct = default);

    /// <summary>Creates a directory inside the workspace after applying the host path guards.</summary>
    /// <param name="path">The workspace-relative directory path.</param>
    /// <param name="ct">The cancellation token.</param>
    Task CreateDirectoryAsync(string path, CancellationToken ct = default);
}
