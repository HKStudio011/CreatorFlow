namespace CreatorFlow.Core.Canvas;

/// <summary>
/// Payload of a canvas node. Only the fields relevant to the node's
/// <see cref="CanvasNodeType"/> are meaningful; unused fields stay null.
/// </summary>
public sealed class CanvasNodeData
{
    /// <summary>Text content for <see cref="CanvasNodeType.Text"/> nodes.</summary>
    public string? TextContent { get; set; }

    /// <summary>
    /// Workspace-relative path of the asset (e.g. <c>assets/photo.png</c>) for
    /// <see cref="CanvasNodeType.Image"/>, <see cref="CanvasNodeType.Video"/>
    /// and <see cref="CanvasNodeType.Audio"/> nodes.
    /// </summary>
    public string? AssetPath { get; set; }
}
