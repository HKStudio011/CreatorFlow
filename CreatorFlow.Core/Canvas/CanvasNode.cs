namespace CreatorFlow.Core.Canvas;

/// <summary>
/// One node on the canvas. Position is stored in canvas coordinates so it can
/// be restored exactly when the project is reopened.
/// </summary>
public sealed class CanvasNode
{
    /// <summary>Stable identifier (GUID string).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Node kind (text/image/video/audio in M1).</summary>
    public CanvasNodeType Type { get; set; }

    /// <summary>X coordinate on the canvas.</summary>
    public double X { get; set; }

    /// <summary>Y coordinate on the canvas.</summary>
    public double Y { get; set; }

    /// <summary>Node payload (text content or asset path).</summary>
    public CanvasNodeData Data { get; set; } = new();
}
