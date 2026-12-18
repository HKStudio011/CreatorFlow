using CreatorFlow.Core.Canvas;
using CreatorFlow.PluginSdk;

namespace Sample.CfNote;

/// <summary>Previews bounded UTF-8 <c>.cfnote</c> files as plain text.</summary>
public sealed class CfNoteFileHandler : IFileHandler
{
    private const int MaximumBytes = 65_536;

    /// <inheritdoc />
    public string Id => "cfnote";

    /// <inheritdoc />
    public IReadOnlyCollection<string> Extensions { get; } = [".cfnote"];

    /// <inheritdoc />
    public FilePreviewKind Kind => FilePreviewKind.Text;

    /// <inheritdoc />
    public bool CanHandle(string path) =>
        string.Equals(Path.GetExtension(path), ".cfnote", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public async Task<FilePreview> PreviewAsync(
        ITextFileReader files,
        string path,
        CancellationToken ct = default)
    {
        await using var stream = await files.OpenReadAsync(path, ct).ConfigureAwait(false);
        var buffer = new byte[MaximumBytes + 1];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }

        if (total > MaximumBytes)
        {
            return new FilePreview(
                path, Kind, CanvasNodeType.Text, "text/plain", TextContent: null, Error: "preview_too_large");
        }

        await using var bounded = new MemoryStream(buffer, 0, total, writable: false);
        using var reader = new StreamReader(bounded);
        var content = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        return new FilePreview(path, Kind, CanvasNodeType.Text, "text/plain", content, Error: null);
    }
}
