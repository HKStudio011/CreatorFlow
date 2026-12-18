using System.Text.Json.Nodes;

namespace CreatorFlow.PluginSdk;

/// <summary>Provides canvas mutations restricted to nodes owned by the current plugin.</summary>
public interface IPluginCanvas
{
    /// <summary>Creates a node from one of the current plugin's declared node definitions.</summary>
    /// <param name="nodeId">The manifest-local node definition identifier.</param>
    /// <param name="properties">The JSON properties conforming to the declared node schema.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The host-assigned canvas node identifier.</returns>
    Task<string> CreateNodeAsync(string nodeId, JsonObject properties, CancellationToken ct = default);

    /// <summary>Updates a canvas node owned by the current plugin.</summary>
    /// <param name="canvasNodeId">The host-assigned canvas node identifier.</param>
    /// <param name="properties">The replacement JSON properties for the node.</param>
    /// <param name="ct">The cancellation token.</param>
    Task UpdateNodeAsync(string canvasNodeId, JsonObject properties, CancellationToken ct = default);
}
