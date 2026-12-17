namespace CreatorFlow.PluginSdk;

/// <summary>Describes and previews one category of workspace file.</summary>
public interface IFileHandler
{
    /// <summary>Gets the stable identifier of this handler.</summary>
    string Id { get; }

    /// <summary>Gets the supported file extensions, including the leading dot.</summary>
    IReadOnlyCollection<string> Extensions { get; }

    /// <summary>Gets the preview category produced by this handler.</summary>
    FilePreviewKind Kind { get; }

    /// <summary>Determines whether this handler supports the specified path.</summary>
    /// <param name="path">The workspace-relative file path.</param>
    /// <returns><see langword="true"/> when the path is supported.</returns>
    bool CanHandle(string path);

    /// <summary>Creates a preview for a workspace file.</summary>
    /// <param name="files">The guarded workspace file reader.</param>
    /// <param name="path">The workspace-relative file path.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The preview metadata and optional text content.</returns>
    Task<FilePreview> PreviewAsync(ITextFileReader files, string path, CancellationToken ct = default);
}
