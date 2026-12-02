namespace CreatorFlow.Core.Canvas;

/// <summary>
/// The whole canvas of one project, persisted to <c>canvas.json</c> inside the
/// project directory (via <c>IWorkspaceFiles</c>).
/// </summary>
public sealed class CanvasDocument
{
    /// <summary>Nodes on the canvas.</summary>
    public List<CanvasNode> Nodes { get; set; } = [];

    /// <summary>Directed connections between nodes.</summary>
    public List<CanvasEdge> Edges { get; set; } = [];
}
