namespace CreatorFlow.PluginSdk;

/// <summary>Contains the executable contributions supplied by a plugin.</summary>
/// <param name="FileHandlers">The file handlers declared in the plugin manifest.</param>
/// <param name="Tools">The tools declared in the plugin manifest.</param>
public sealed record PluginContributions(
    IReadOnlyList<IFileHandler> FileHandlers,
    IReadOnlyList<IPluginTool> Tools);
