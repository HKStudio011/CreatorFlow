using CreatorFlow.Core.Canvas;
using CreatorFlow.PluginSdk;

namespace CreatorFlow.Core.FileHandlers;

/// <summary>Provides the legacy fallback for unknown file extensions.</summary>
public sealed class UnsupportedFileHandler : IFileHandler
{
    /// <inheritdoc />
    public string Id => "unsupported";

    /// <inheritdoc />
    public IReadOnlyCollection<string> Extensions { get; } = [];

    /// <inheritdoc />
    public FilePreviewKind Kind => FilePreviewKind.Unsupported;

    /// <inheritdoc />
    public bool CanHandle(string path) => true;

    /// <inheritdoc />
    public Task<FilePreview> PreviewAsync(ITextFileReader files, string path, CancellationToken ct = default) =>
        Task.FromResult(new FilePreview(
            path,
            Kind,
            CanvasNodeType.Image,
            MimeType: null,
            TextContent: null,
            Error: "unsupported_extension"));
}
