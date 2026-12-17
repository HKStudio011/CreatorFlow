using CreatorFlow.PluginSdk;

namespace CreatorFlow.Core.FileHandlers;

/// <summary>Handles bounded plain-text previews.</summary>
public sealed class TextFileHandler : IFileHandler
{
    /// <inheritdoc />
    public string Id => "text";

    /// <inheritdoc />
    public IReadOnlyCollection<string> Extensions { get; } = [".txt"];

    /// <inheritdoc />
    public FilePreviewKind Kind => FilePreviewKind.Text;

    /// <inheritdoc />
    public bool CanHandle(string path) =>
        Extensions.Contains(Path.GetExtension(path) ?? "", StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public Task<FilePreview> PreviewAsync(ITextFileReader files, string path, CancellationToken ct = default) =>
        BoundedTextPreview.CreateAsync(files, path, Kind, "text/plain", ct);
}

/// <summary>Handles bounded Markdown previews.</summary>
public sealed class MarkdownFileHandler : IFileHandler
{
    /// <inheritdoc />
    public string Id => "markdown";

    /// <inheritdoc />
    public IReadOnlyCollection<string> Extensions { get; } = [".md", ".markdown"];

    /// <inheritdoc />
    public FilePreviewKind Kind => FilePreviewKind.Markdown;

    /// <inheritdoc />
    public bool CanHandle(string path) =>
        Extensions.Contains(Path.GetExtension(path) ?? "", StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public Task<FilePreview> PreviewAsync(ITextFileReader files, string path, CancellationToken ct = default) =>
        BoundedTextPreview.CreateAsync(files, path, Kind, "text/markdown", ct);
}
