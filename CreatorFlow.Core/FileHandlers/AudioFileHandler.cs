using CreatorFlow.Core.Canvas;
using CreatorFlow.PluginSdk;

namespace CreatorFlow.Core.FileHandlers;

/// <summary>Handles the built-in audio extension allowlist.</summary>
public sealed class AudioFileHandler : IFileHandler
{
    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav",
        [".ogg"] = "audio/ogg",
        [".m4a"] = "audio/mp4",
        [".flac"] = "audio/flac",
    };

    /// <inheritdoc />
    public string Id => "audio";

    /// <inheritdoc />
    public IReadOnlyCollection<string> Extensions { get; } = [".mp3", ".wav", ".ogg", ".m4a", ".flac"];

    /// <inheritdoc />
    public FilePreviewKind Kind => FilePreviewKind.Audio;

    /// <inheritdoc />
    public bool CanHandle(string path) =>
        Extensions.Contains(Path.GetExtension(path) ?? "", StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public Task<FilePreview> PreviewAsync(ITextFileReader files, string path, CancellationToken ct = default)
    {
        MimeTypes.TryGetValue(Path.GetExtension(path) ?? "", out var mimeType);
        return Task.FromResult(new FilePreview(
            path, Kind, CanvasNodeType.Audio, mimeType, TextContent: null, Error: null));
    }
}
