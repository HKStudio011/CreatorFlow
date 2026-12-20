using System.Text.Json;
using System.Text.Json.Nodes;
using CreatorFlow.PluginSdk;

namespace Sample.CfNote;

/// <summary>Creates a bounded note asset and its declarative canvas node.</summary>
public sealed class CreateNoteTool : IPluginTool
{
    /// <inheritdoc />
    public string Id => "create_note";

    /// <inheritdoc />
    public async Task<JsonElement> InvokeAsync(
        JsonElement input,
        IPluginToolContext context,
        CancellationToken ct = default)
    {
        if (input.ValueKind != JsonValueKind.Object
            || !input.TryGetProperty("name", out var nameElement)
            || nameElement.ValueKind != JsonValueKind.String
            || !input.TryGetProperty("body", out var bodyElement)
            || bodyElement.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException("plugin_tool_input_invalid", nameof(input));
        }

        var name = nameElement.GetString()!;
        if (name.Length is < 1 or > 80
            || name.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
        {
            throw new ArgumentException("plugin_tool_input_invalid", nameof(input));
        }

        var body = bodyElement.GetString()!;
        var path = $"assets/{name}.cfnote";
        await context.Workspace.CreateDirectoryAsync("assets", ct).ConfigureAwait(false);
        await context.Workspace.WriteTextAsync(path, body, ct).ConfigureAwait(false);
        var canvasNodeId = await context.Canvas.CreateNodeAsync(
            "note",
            new JsonObject { ["body"] = body, ["asset_path"] = path },
            ct).ConfigureAwait(false);
        // Plugin-owned types must not reach the reflection JsonSerializer: System.Text.Json caches
        // their metadata process-wide, which pins this collectible load context and blocks unload.
        return JsonSerializer.SerializeToElement(
            new JsonObject { ["path"] = path, ["canvasNodeId"] = canvasNodeId });
    }
}
