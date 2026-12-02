namespace CreatorFlow.Core.Canvas;

/// <summary>Types of node supported on the canvas. M1 covers the basic four.</summary>
public enum CanvasNodeType
{
    /// <summary>Free-form text (script, notes).</summary>
    Text,

    /// <summary>Image asset inside the project's <c>assets/</c> folder.</summary>
    Image,

    /// <summary>Video asset inside the project's <c>assets/</c> folder.</summary>
    Video,

    /// <summary>Audio asset inside the project's <c>assets/</c> folder.</summary>
    Audio,
}
