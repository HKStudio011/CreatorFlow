using Blazor.Diagrams.Core.Geometry;
using Blazor.Diagrams.Core.Models;
using CreatorFlow.Core.Canvas;

namespace CreatorFlow.UI.Components.Canvas;

/// <summary>
/// <see cref="NodeModel"/> that carries the domain <see cref="CanvasNode"/> so
/// the diagram can be synced back into <c>canvas.json</c> on save.
/// </summary>
public class CanvasNodeModel : NodeModel
{
    /// <summary>Wraps a domain node, positioning it at its saved coordinates.</summary>
    public CanvasNodeModel(CanvasNode node)
        : base(new Point(node.X, node.Y))
    {
        Node = node;
        Title = node.Type switch
        {
            CanvasNodeType.Text => "Text",
            CanvasNodeType.Image => "Image",
            CanvasNodeType.Video => "Video",
            CanvasNodeType.Audio => "Audio",
            CanvasNodeType.ImageGeneration => "Image generation",
            CanvasNodeType.VideoGeneration => "Video generation",
            CanvasNodeType.Shot => "Shot",
            _ => "Node",
        };

        AddPort(PortAlignment.Left);
        AddPort(PortAlignment.Right);
        AddPort(PortAlignment.Top);
        AddPort(PortAlignment.Bottom);
    }

    /// <summary>The domain node this model wraps.</summary>
    public CanvasNode Node { get; }

    /// <summary>Data URI for the asset preview (set once the asset is read, for small assets only).</summary>
    public string? AssetUrl { get; set; }
}
