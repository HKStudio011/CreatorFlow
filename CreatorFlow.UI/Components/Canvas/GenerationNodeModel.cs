using CreatorFlow.Core.Canvas;

namespace CreatorFlow.UI.Components.Canvas;

/// <summary>Diagram model for image/video generation nodes with a dedicated editor widget.</summary>
public sealed class GenerationNodeModel : CanvasNodeModel
{
    /// <summary>Wraps a generation domain node.</summary>
    public GenerationNodeModel(CanvasNode node) : base(node) { }
}
