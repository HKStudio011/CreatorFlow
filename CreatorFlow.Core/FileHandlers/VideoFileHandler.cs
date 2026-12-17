using CreatorFlow.Core.Canvas;
using CreatorFlow.PluginSdk;

namespace CreatorFlow.Core.FileHandlers;

/// <summary>Handles the built-in video extension allowlist.</summary>
public sealed class VideoFileHandler : IFileHandler
{
    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm",
        [".mov"] = "video/quicktime",
        [".mkv"] = "video/x-matroska",
    };

    /// <inheritdoc />
    public string Id => "video";

    /// <inheritdoc />
    public IReadOnlyCollection<string> Extensions { get; } = [".mp4", ".webm", ".mov", ".mkv"];

    /// <inheritdoc />
    public FilePreviewKind Kind => FilePreviewKind.Video;

    /// <inheritdoc />
    public bool CanHandle(string path) =>
        Extensions.Contains(Path.GetExtension(path) ?? "", StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public Task<FilePreview> PreviewAsync(ITextFileReader files, string path, CancellationToken ct = default)
    {
        MimeTypes.TryGetValue(Path.GetExtension(path) ?? "", out var mimeType);
        return Task.FromResult(new FilePreview(
            path, Kind, CanvasNodeType.Video, mimeType, TextContent: null, Error: null));
    }
}
