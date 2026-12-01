namespace CreatorFlow.Core.Workspace;

/// <summary>
/// Application-level settings persisted to <c>settings.json</c>. Loading returns
/// defaults when the file does not exist; saving always rewrites the whole file
/// (no merge).
/// </summary>
public sealed class AppSettings
{
    /// <summary>Base URL of the local OpenAI-compatible LLM server.</summary>
    public string LlmBaseUrl { get; set; } = "http://localhost:1234/v1";

    /// <summary>Optional API key for the LLM server (e.g. Unsloth <c>sk-unsloth-…</c>).</summary>
    public string? LlmApiKey { get; set; }

    /// <summary>Base URL of the local ComfyUI server.</summary>
    public string ComfyUiUrl { get; set; } = "http://127.0.0.1:8188";

    /// <summary>UI language code (e.g. <c>vi</c>, <c>en</c>).</summary>
    public string Language { get; set; } = "vi";

    /// <summary>Absolute path of the settings file this instance is bound to.</summary>
    public string SettingsPath { get; private set; } = "";

    /// <summary>Creates a default settings instance (also used by the JSON serializer).</summary>
    public AppSettings() { }

    private AppSettings(string settingsPath)
    {
        SettingsPath = settingsPath;
    }

    /// <summary>
    /// Loads settings from <paramref name="settingsPath"/>, or returns defaults
    /// when the file does not exist.
    /// </summary>
    /// <exception cref="System.Text.Json.JsonException">The file exists but is not valid JSON.</exception>
    public static AppSettings Load(string settingsPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsPath);

        if (!File.Exists(settingsPath))
            return new AppSettings(settingsPath);

        var directory = Path.GetDirectoryName(settingsPath)
            ?? throw new ArgumentException("Settings path must include a directory.", nameof(settingsPath));
        var files = new WorkspaceFiles(directory);
        var fileName = Path.GetFileName(settingsPath);
        var values = files.ReadJsonAsync<AppSettings>(fileName).GetAwaiter().GetResult();
        values.SettingsPath = settingsPath;
        return values;
    }

    /// <summary>Rewrites the whole settings file atomically.</summary>
    public void Save()
    {
        var directory = Path.GetDirectoryName(SettingsPath)
            ?? throw new InvalidOperationException("Settings path must include a directory.");
        Directory.CreateDirectory(directory);

        var files = new WorkspaceFiles(directory);
        files.WriteJsonAsync(Path.GetFileName(SettingsPath), this).GetAwaiter().GetResult();
    }
}
