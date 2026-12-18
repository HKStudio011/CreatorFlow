namespace CreatorFlow.PluginSdk;

/// <summary>Defines the entry point for a CreatorFlow plugin.</summary>
public interface ICreatorFlowPlugin
{
    /// <summary>Creates the file-handler and tool contributions declared by the plugin manifest.</summary>
    /// <returns>The contributions supplied by this plugin.</returns>
    PluginContributions CreateContributions();
}
