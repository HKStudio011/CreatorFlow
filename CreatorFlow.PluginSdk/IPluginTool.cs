using System.Text.Json;

namespace CreatorFlow.PluginSdk;

/// <summary>Defines a structured JSON tool supplied by a plugin.</summary>
public interface IPluginTool
{
    /// <summary>Gets the stable manifest-local tool identifier.</summary>
    string Id { get; }

    /// <summary>Invokes the tool with validated JSON input.</summary>
    /// <param name="input">The JSON input arguments.</param>
    /// <param name="context">The guarded host operations available to the tool.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The structured JSON tool result.</returns>
    Task<JsonElement> InvokeAsync(JsonElement input, IPluginToolContext context, CancellationToken ct = default);
}
