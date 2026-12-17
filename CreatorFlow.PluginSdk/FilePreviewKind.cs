namespace CreatorFlow.PluginSdk;

/// <summary>Categories of file preview supported by CreatorFlow.</summary>
public enum FilePreviewKind
{
    /// <summary>An image preview.</summary>
    Image,

    /// <summary>A video preview.</summary>
    Video,

    /// <summary>An audio preview.</summary>
    Audio,

    /// <summary>A plain-text preview.</summary>
    Text,

    /// <summary>A Markdown preview.</summary>
    Markdown,

    /// <summary>An unsupported file.</summary>
    Unsupported,
}
