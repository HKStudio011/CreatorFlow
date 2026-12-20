namespace CreatorFlow.Core.Plugins;

/// <summary>Contains manifest data read from a local plugin package without loading plugin code.</summary>
/// <param name="Manifest">The validated package manifest.</param>
public sealed record PluginInspection(PluginManifest Manifest);