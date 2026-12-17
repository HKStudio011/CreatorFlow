using CreatorFlow.Core.Canvas;
using CreatorFlow.PluginSdk;

namespace CreatorFlow.Core.FileHandlers;

internal static class BoundedTextPreview
{
    private const int MaximumBytes = 65_536;

    public static async Task<FilePreview> CreateAsync(
        ITextFileReader files,
        string path,
        FilePreviewKind kind,
        string mimeType,
        CancellationToken ct)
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
                path, kind, CanvasNodeType.Text, mimeType, TextContent: null, Error: "preview_too_large");
        }

        await using var bounded = new MemoryStream(buffer, 0, total, writable: false);
        using var reader = new StreamReader(bounded);
        var content = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        return new FilePreview(path, kind, CanvasNodeType.Text, mimeType, content, Error: null);
    }
}
