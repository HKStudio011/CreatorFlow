namespace CreatorFlow.Core.Plugins;

/// <summary>Describes the validated contents of a plugin package manifest.</summary>
/// <param name="Id">The canonical plugin identifier.</param>
/// <param name="Version">The semantic plugin version.</param>
/// <param name="SdkVersion">The plugin SDK major version.</param>
/// <param name="EntryAssembly">The package-relative managed entry assembly path.</param>
/// <param name="EntryType">The namespace-qualified entry type name.</param>
/// <param name="FileHandlers">The declared file-handler identifiers.</param>
/// <param name="Nodes">The declared canvas node definitions.</param>
/// <param name="Tools">The declared tool definitions.</param>
public sealed record PluginManifest(
    string Id,
    string Version,
    int SdkVersion,
    string EntryAssembly,
    string EntryType,
    IReadOnlyList<string> FileHandlers,
    IReadOnlyList<PluginNodeDefinition> Nodes,
    IReadOnlyList<PluginToolDefinition> Tools);
