using System.Text.Json;

namespace CreatorFlow.Core.Workspace;

/// <summary>
/// Loads and saves <see cref="AppSettings"/> as one settings.json
/// (full overwrite, atomic; corrupt files fall back to defaults and are renamed
/// aside, never silently overwritten — contract C4).
/// </summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _settingsPath;

    public SettingsService(string settingsPath)
    {
        _settingsPath = settingsPath;
    }

    /// <summary>Current settings (in-memory singleton).</summary>
    public AppSettings Current { get; } = new();

    /// <summary>Loads settings from disk; missing or corrupt files yield defaults.</summary>
    public async Task Load(CancellationToken ct = default)
    {
        if (!File.Exists(_settingsPath))
            return;

        try
        {
            var json = await File.ReadAllTextAsync(_settingsPath, ct).ConfigureAwait(false);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json);
            if (loaded is not null)
            {
                Current.Language = loaded.Language;
                Current.Providers = loaded.Providers;
            }
        }
        catch (JsonException)
        {
            // Preserve the corrupt file for inspection instead of overwriting it.
            var corruptPath = _settingsPath.Replace(
                ".json",
                $".corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}.json");
            if (File.Exists(corruptPath))
                corruptPath += "." + Guid.NewGuid().ToString("N")[..6];
            File.Move(_settingsPath, corruptPath);
        }
    }

    /// <summary>Saves the current settings (full overwrite, atomic tmp+rename).</summary>
    public async Task Save(CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        var json = JsonSerializer.Serialize(Current, JsonOptions);
        var tmp = _settingsPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(tmp, json, ct).ConfigureAwait(false);
            File.Move(tmp, _settingsPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }
}
