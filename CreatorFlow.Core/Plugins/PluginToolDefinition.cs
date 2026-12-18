using System.Text.Json;

namespace CreatorFlow.Core.Plugins;

/// <summary>Describes a structured JSON tool declared by a plugin.</summary>
/// <param name="Id">The manifest-local tool identifier.</param>
/// <param name="Description">The tool description shown to agents and users.</param>
/// <param name="ReadOnly">Whether invocation only reads project data.</param>
/// <param name="InputSchema">The JSON Schema used to validate tool input.</param>
public sealed record PluginToolDefinition(
    string Id,
    string Description,
    bool ReadOnly,
    JsonElement InputSchema);
