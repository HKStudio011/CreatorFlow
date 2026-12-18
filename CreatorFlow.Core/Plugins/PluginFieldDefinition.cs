namespace CreatorFlow.Core.Plugins;

/// <summary>Describes one built-in renderer field in a declarative plugin node.</summary>
/// <param name="Id">The node-local field identifier.</param>
/// <param name="Type">The supported field renderer type.</param>
/// <param name="Title">The display title.</param>
/// <param name="Required">Whether a value is required.</param>
/// <param name="Options">The allowed options for a select field.</param>
public sealed record PluginFieldDefinition(
    string Id,
    string Type,
    string Title,
    bool Required,
    IReadOnlyList<string> Options);
