namespace CreatorFlow.PluginSdk;

/// <summary>Exposes the guarded host operations available to one plugin tool invocation.</summary>
public interface IPluginToolContext
{
    /// <summary>Gets the bounded, workspace-scoped file operations.</summary>
    IPluginWorkspace Workspace { get; }

    /// <summary>Gets the canvas operations restricted to nodes owned by the current plugin.</summary>
    IPluginCanvas Canvas { get; }
}
