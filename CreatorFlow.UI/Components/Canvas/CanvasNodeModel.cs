using Blazor.Diagrams.Core.Geometry;
using Blazor.Diagrams.Core.Models;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.Plugins;

namespace CreatorFlow.UI.Components.Canvas;

/// <summary>
/// <see cref="NodeModel"/> that carries the domain <see cref="CanvasNode"/> so
/// the diagram can be synced back into <c>canvas.json</c> on save.
/// </summary>
public class CanvasNodeModel : NodeModel
{
    /// <summary>Wraps a domain node, positioning it at its saved coordinates.</summary>
    public CanvasNodeModel(CanvasNode node, PluginNodeDefinition? pluginSchema = null)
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
            CanvasNodeType.Plugin => "Plugin unavailable",
            _ => "Node",
        };
        SetPluginSchema(pluginSchema);

        AddPort(PortAlignment.Left);
        AddPort(PortAlignment.Right);
        AddPort(PortAlignment.Top);
        AddPort(PortAlignment.Bottom);
    }

    /// <summary>The domain node this model wraps.</summary>
    public CanvasNode Node { get; }

    /// <summary>Data URI for the asset preview (set once the asset is read, for small assets only).</summary>
    public string? AssetUrl { get; set; }

    /// <summary>Current compatible plugin schema, or null for the unavailable fallback.</summary>
    public PluginNodeDefinition? PluginSchema { get; private set; }

    /// <summary>Applies a catalog schema only when its version matches the persisted node.</summary>
    public void SetPluginSchema(PluginNodeDefinition? schema)
    {
        if (Node.Type != CanvasNodeType.Plugin) return;
        PluginSchema = schema is not null && schema.SchemaVersion == Node.Data.PluginSchemaVersion
            ? schema
            : null;
        Title = PluginSchema?.Title ?? "Plugin unavailable";
    }
}
