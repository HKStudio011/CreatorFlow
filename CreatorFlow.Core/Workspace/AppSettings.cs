namespace CreatorFlow.Core.Workspace;

/// <summary>One AI/media provider configuration (used from M2/M3 onward).</summary>
public sealed class ProviderConfig
{
    /// <summary>Unique id, e.g. "unsloth", "lmstudio", "comfyui-local".</summary>
    public string Id { get; set; } = "";

    /// <summary>Provider kind: "openai-compatible" or "comfyui".</summary>
    public string Kind { get; set; } = "";

    /// <summary>Base URL of the local server, e.g. http://localhost:8000.</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>Optional API key (local servers usually need none).</summary>
    public string? ApiKey { get; set; }
}

/// <summary>App-level settings, persisted as a single settings.json (full overwrite).</summary>
public sealed class AppSettings
{
    /// <summary>UI language code (default Vietnamese).</summary>
    public string Language { get; set; } = "vi";

    /// <summary>Configured providers (LLM and media generation).</summary>
    public List<ProviderConfig> Providers { get; set; } = [];
}
