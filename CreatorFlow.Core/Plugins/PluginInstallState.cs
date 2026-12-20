namespace CreatorFlow.Core.Plugins;

/// <summary>Persisted installation preference for one plugin package.</summary>
public sealed class PluginInstallState
{
    /// <summary>Gets or sets the canonical plugin identifier.</summary>
    public string Id { get; set; } = "";

    /// <summary>Gets or sets the installed semantic plugin version.</summary>
    public string Version { get; set; } = "";

    /// <summary>Gets or sets the package path relative to the directory containing settings.json.</summary>
    public string InstallPath { get; set; } = "";

    /// <summary>Gets or sets whether the plugin is enabled for application startup.</summary>
    public bool Enabled { get; set; } = true;
}