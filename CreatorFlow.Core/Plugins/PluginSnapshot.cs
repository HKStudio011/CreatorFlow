using System.Collections.ObjectModel;
using CreatorFlow.PluginSdk;

namespace CreatorFlow.Core.Plugins;

/// <summary>Contains an immutable, atomically published view of the plugin catalog.</summary>
public sealed class PluginSnapshot
{
    internal static readonly PluginSnapshot Empty = new(
        [],
        new Dictionary<string, PluginNodeDefinition>(),
        [],
        new Dictionary<string, PluginDescriptor>());

    internal PluginSnapshot(
        IEnumerable<IFileHandler> handlers,
        IEnumerable<KeyValuePair<string, PluginNodeDefinition>> nodeSchemas,
        IEnumerable<PluginToolDescriptor> tools,
        IEnumerable<KeyValuePair<string, PluginDescriptor>> plugins)
    {
        Handlers = new ReadOnlyCollection<IFileHandler>(handlers.ToArray());
        NodeSchemas = new ReadOnlyDictionary<string, PluginNodeDefinition>(
            new Dictionary<string, PluginNodeDefinition>(nodeSchemas, StringComparer.Ordinal));
        Tools = new ReadOnlyCollection<PluginToolDescriptor>(tools.ToArray());
        Plugins = new ReadOnlyDictionary<string, PluginDescriptor>(
            new Dictionary<string, PluginDescriptor>(plugins, StringComparer.Ordinal));
    }

    /// <summary>Gets all loaded plugin file handlers in deterministic plugin/manifest order.</summary>
    public IReadOnlyList<IFileHandler> Handlers { get; }

    /// <summary>Gets declarative node schemas keyed by <c>pluginId:nodeId</c>.</summary>
    public IReadOnlyDictionary<string, PluginNodeDefinition> NodeSchemas { get; }

    /// <summary>Gets the descriptors of all currently invocable plugin tools.</summary>
    public IReadOnlyList<PluginToolDescriptor> Tools { get; }

    /// <summary>Gets lifecycle descriptors keyed by plugin identifier.</summary>
    public IReadOnlyDictionary<string, PluginDescriptor> Plugins { get; }
}
