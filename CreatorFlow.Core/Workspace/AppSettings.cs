using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Plugins;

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

    /// <summary>Model identifier sent to the server (many local servers accept any value).</summary>
    public string LlmModel { get; set; } = "local-model";

    /// <summary>Base URL of the local ComfyUI server.</summary>
    public string ComfyUiUrl { get; set; } = "http://127.0.0.1:8188";

    /// <summary>Executable name or absolute path of FFmpeg.</summary>
    public string FFmpegPath { get; set; } = "ffmpeg";

    /// <summary>Executable name or absolute path of FFprobe.</summary>
    public string FFprobePath { get; set; } = "ffprobe";

    /// <summary>UI language code (e.g. <c>vi</c>, <c>en</c>).</summary>
    public string Language { get; set; } = "vi";

    /// <summary>Global MCP server definitions and their saved tool permissions.</summary>
    public List<McpServerDefinition> McpServers { get; set; } = [];

    /// <summary>Optional external MCP server settings. Null preserves legacy settings until first use.</summary>
    public McpServerSettings? McpServer { get; set; }

    /// <summary>Installation preferences for app-managed plugin packages.</summary>
    public List<PluginInstallState> Plugins { get; set; } = [];

    /// <summary>Absolute path of the settings file this instance is bound to. Not serialized.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string SettingsPath { get; private set; } = "";

    /// <summary>
    /// Set when <see cref="LoadOrDefault"/> had to fall back to defaults because
    /// the settings file was unreadable. Null when loading succeeded or the file
    /// did not exist. Not serialized.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? LoadError { get; private set; }

    private readonly object _sync = new();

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
        values.McpServers ??= [];
        values.Plugins ??= [];
        values.SettingsPath = settingsPath;
        return values;
    }

    /// <summary>
    /// Like <see cref="Load"/>, but never throws for a broken settings file:
    /// returns defaults and sets <see cref="LoadError"/> so the app can surface
    /// the problem instead of crashing at startup. The broken file is kept
    /// untouched for user recovery.
    /// </summary>
    public static AppSettings LoadOrDefault(string settingsPath)
    {
        try
        {
            return Load(settingsPath);
        }
        catch (System.Text.Json.JsonException ex)
        {
            return new AppSettings(settingsPath)
            {
                LoadError = $"settings.json is invalid and was left unchanged: {ex.Message}",
            };
        }
    }

    /// <summary>Rewrites the whole settings file atomically (thread-safe snapshot).</summary>
    public void Save()
    {
        lock (_sync)
        {
            var directory = Path.GetDirectoryName(SettingsPath)
                ?? throw new InvalidOperationException("Settings path must include a directory.");
            Directory.CreateDirectory(directory);

            var files = new WorkspaceFiles(directory);
            files.WriteJsonAsync(Path.GetFileName(SettingsPath), this).GetAwaiter().GetResult();
        }
    }
}
