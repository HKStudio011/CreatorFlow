namespace CreatorFlow.Core.Plugins;

/// <summary>Describes a declarative canvas node supplied by a plugin.</summary>
/// <param name="Id">The manifest-local node identifier.</param>
/// <param name="SchemaVersion">The plugin-defined schema version.</param>
/// <param name="Title">The display title.</param>
/// <param name="Fields">The ordered node fields.</param>
public sealed record PluginNodeDefinition(
    string Id,
    int SchemaVersion,
    string Title,
    IReadOnlyList<PluginFieldDefinition> Fields);
