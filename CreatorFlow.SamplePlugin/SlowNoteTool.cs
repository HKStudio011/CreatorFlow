using System.Text.Json;
using System.Text.Json.Nodes;
using CreatorFlow.PluginSdk;

namespace Sample.CfNote;

/// <summary>Waits indefinitely while honoring cooperative cancellation.</summary>
public sealed class SlowNoteTool : IPluginTool
{
    /// <inheritdoc />
    public string Id => "slow_note";

    /// <inheritdoc />
    public async Task<JsonElement> InvokeAsync(
        JsonElement input,
        IPluginToolContext context,
        CancellationToken ct = default)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        // Plugin-owned types must not reach the reflection JsonSerializer: System.Text.Json caches
        // their metadata process-wide, which pins this collectible load context and blocks unload.
        return JsonSerializer.SerializeToElement(new JsonObject { ["completed"] = true });
    }
}
