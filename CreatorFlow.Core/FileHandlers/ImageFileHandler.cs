using CreatorFlow.Core.Canvas;
using CreatorFlow.PluginSdk;

namespace CreatorFlow.Core.FileHandlers;

/// <summary>Handles the built-in image extension allowlist.</summary>
public sealed class ImageFileHandler : IFileHandler
{
    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".bmp"] = "image/bmp",
    };

    /// <inheritdoc />
    public string Id => "image";

    /// <inheritdoc />
    public IReadOnlyCollection<string> Extensions { get; } = [".png", ".jpg", ".jpeg", ".webp", ".bmp"];

    /// <inheritdoc />
    public FilePreviewKind Kind => FilePreviewKind.Image;

    /// <inheritdoc />
    public bool CanHandle(string path) =>
        Extensions.Contains(Path.GetExtension(path) ?? "", StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public Task<FilePreview> PreviewAsync(ITextFileReader files, string path, CancellationToken ct = default)
    {
        MimeTypes.TryGetValue(Path.GetExtension(path) ?? "", out var mimeType);
        return Task.FromResult(new FilePreview(
            path, Kind, CanvasNodeType.Image, mimeType, TextContent: null, Error: null));
    }
}
