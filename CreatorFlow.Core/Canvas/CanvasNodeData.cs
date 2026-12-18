using System.Text.Json.Nodes;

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

    /// <summary>Prompt for <see cref="CanvasNodeType.ImageGeneration"/> and <see cref="CanvasNodeType.VideoGeneration"/> nodes.</summary>
    public string? Prompt { get; set; }

    /// <summary>Workflow template name for a generation node (for example <c>text2img</c>).</summary>
    public string? Workflow { get; set; }

    /// <summary>Id of the latest <c>mediaTasks/&lt;id&gt;.json</c> task started by this node.</summary>
    public string? TaskId { get; set; }

    /// <summary>Optional provider-specific generation parameters.</summary>
    public Dictionary<string, string> Params { get; set; } = new();

    /// <summary>Display title for a <see cref="CanvasNodeType.Shot"/> node.</summary>
    public string? ShotTitle { get; set; }

    /// <summary>Duration in seconds for a <see cref="CanvasNodeType.Shot"/> node.</summary>
    public double? DurationSeconds { get; set; }

    /// <summary>Zero-based sequence position for a <see cref="CanvasNodeType.Shot"/> node.</summary>
    public int? ShotOrder { get; set; }

    /// <summary>Plugin-qualified node type (<c>pluginId:nodeId</c>) for a plugin node.</summary>
    public string? PluginType { get; set; }

    /// <summary>Plugin-defined schema version used when the node was created.</summary>
    public int? PluginSchemaVersion { get; set; }

    /// <summary>Raw declarative properties, including fields unknown to the current schema.</summary>
    public JsonObject PluginProperties { get; set; } = new();
}
