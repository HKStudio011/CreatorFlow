using CreatorFlow.Core.Canvas;

namespace CreatorFlow.PluginSdk;

/// <summary>Contains file preview metadata, optional text, and a stable error code.</summary>
/// <param name="Path">The workspace-relative file path.</param>
/// <param name="Kind">The preview category.</param>
/// <param name="NodeType">The canvas node type corresponding to the file.</param>
/// <param name="MimeType">The file MIME type, when known.</param>
/// <param name="TextContent">The bounded text content, when available.</param>
/// <param name="Error">The stable preview error code, when previewing failed.</param>
public sealed record FilePreview(
    string Path,
    FilePreviewKind Kind,
    CanvasNodeType NodeType,
    string? MimeType,
    string? TextContent,
    string? Error);
