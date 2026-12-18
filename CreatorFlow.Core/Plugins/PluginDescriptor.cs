namespace CreatorFlow.Core.Plugins;

/// <summary>Describes one plugin version and its sanitized lifecycle status.</summary>
/// <param name="Id">The canonical plugin identifier.</param>
/// <param name="Version">The semantic plugin version.</param>
/// <param name="Status">The current lifecycle status.</param>
/// <param name="Error">A stable sanitized error code, when faulted.</param>
public sealed record PluginDescriptor(
    string Id,
    string Version,
    PluginStatus Status,
    string? Error)
{
    internal WeakReference? LoadContextReference { get; init; }
}
