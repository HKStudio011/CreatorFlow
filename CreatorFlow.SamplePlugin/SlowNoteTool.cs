using System.Text.Json;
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
        return JsonSerializer.SerializeToElement(new { completed = true });
    }
}
