using CreatorFlow.Core.Canvas;
using Microsoft.AspNetCore.Components;

namespace CreatorFlow.UI.Components.Canvas;

/// <summary>Shared canvas services needed by generation node widgets.</summary>
/// <param name="ProjectName">Project containing the canvas.</param>
/// <param name="Document">Shared document being edited.</param>
/// <param name="Store">Store used for node and edge operations.</param>
/// <param name="OnGenerated">Callback that renders and persists a generated output node.</param>
public sealed record CanvasGenerationContext(
    string ProjectName,
    CanvasDocument Document,
    CanvasStore Store,
    EventCallback<CanvasNode> OnGenerated);
