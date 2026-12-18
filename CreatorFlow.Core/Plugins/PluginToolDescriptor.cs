using System.Text.Json;

namespace CreatorFlow.Core.Plugins;

/// <summary>Describes an invocable plugin tool without exposing its assembly load context.</summary>
/// <param name="PluginId">The owning plugin identifier.</param>
/// <param name="Id">The manifest-local tool identifier.</param>
/// <param name="Description">The tool description shown to agents and users.</param>
/// <param name="ReadOnly">Whether invocation only reads project data.</param>
/// <param name="InputSchema">The JSON Schema used to validate input.</param>
public sealed record PluginToolDescriptor(
    string PluginId,
    string Id,
    string Description,
    bool ReadOnly,
    JsonElement InputSchema)
{
    /// <summary>Gets the externally exposed, plugin-qualified tool name.</summary>
    public string Name => $"plugin__{PluginId}__{Id}";
}
