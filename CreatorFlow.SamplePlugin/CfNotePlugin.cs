using CreatorFlow.PluginSdk;

namespace Sample.CfNote;

/// <summary>Creates the contributions of the sample CreatorFlow note plugin.</summary>
public sealed class CfNotePlugin : ICreatorFlowPlugin
{
    /// <inheritdoc />
    public PluginContributions CreateContributions() => new(
        [new CfNoteFileHandler()],
        [new CreateNoteTool(), new SlowNoteTool()]);
}
