namespace CreatorFlow.Core.Plugins;

/// <summary>Describes the observable lifecycle state of a plugin.</summary>
public enum PluginStatus
{
    /// <summary>The package is being inspected and loaded.</summary>
    Loading,

    /// <summary>The plugin contributions are available for new operations.</summary>
    Loaded,

    /// <summary>New operations are blocked and active operations are draining.</summary>
    Draining,

    /// <summary>Unload has not completed within the bounded observation period.</summary>
    UnloadPending,

    /// <summary>The collectible assembly load context has been released and collected.</summary>
    Unloaded,

    /// <summary>The most recent plugin load or update failed.</summary>
    Faulted,
}
