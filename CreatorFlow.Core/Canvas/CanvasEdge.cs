namespace CreatorFlow.Core.Canvas;

/// <summary>A directed connection between two nodes on the canvas.</summary>
public sealed class CanvasEdge
{
    /// <summary>Stable identifier (GUID string).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Id of the source node.</summary>
    public string Source { get; set; } = "";

    /// <summary>Id of the target node.</summary>
    public string Target { get; set; } = "";
}
