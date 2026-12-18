namespace CreatorFlow.Core.Canvas;

/// <summary>Types of node supported on the canvas (asset, text, and media generation).</summary>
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

    /// <summary>Text-to-image generation through the configured media provider.</summary>
    ImageGeneration,

    /// <summary>Text-to-video generation through the configured media provider.</summary>
    VideoGeneration,

    /// <summary>One ordered shot from an applied storyboard.</summary>
    Shot,

    /// <summary>Declarative node owned by a loaded plugin.</summary>
    Plugin,
}
