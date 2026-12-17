namespace CreatorFlow.PluginSdk;

/// <summary>Opens workspace files for bounded text previews.</summary>
public interface ITextFileReader
{
    /// <summary>Gets the absolute workspace root directory.</summary>
    string RootDirectory { get; }

    /// <summary>Opens a workspace file for reading.</summary>
    /// <param name="path">The workspace-relative file path.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A read-only stream for the file.</returns>
    Task<Stream> OpenReadAsync(string path, CancellationToken ct = default);
}
