namespace CreatorFlow.Core.Canvas;

/// <summary>
/// Computes a cheap signature of the canvas CONTENT (not just the node count),
/// used to detect when the diagram is stale after agent edits — including
/// update_text_node which does not change the node count.
/// </summary>
public static class CanvasSignature
{
    /// <summary>
    /// Returns a stable string built from each node's id, type, position, content,
    /// asset path and shot metadata. Any change to nodes, edges, content or position
    /// changes the signature.
    /// </summary>
    public static string Compute(CanvasDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Compute(document.Nodes) + "#" + string.Join(";", document.Edges
            .OrderBy(e => e.Id, StringComparer.Ordinal)
            .Select(e => $"{e.Id}|{e.Source}|{e.Target}"));
    }

    /// <summary>Signature over just the nodes (no edges), for comparing the diagram vs the document.</summary>
    public static string Compute(IEnumerable<CanvasNode> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        return string.Join(";", nodes
            .OrderBy(n => n.Id, StringComparer.Ordinal)
            .Select(n => $"{n.Id}|{n.Type}|{n.X}|{n.Y}|{n.Data.TextContent}|{n.Data.AssetPath}|{n.Data.Prompt}|{n.Data.Workflow}|{n.Data.TaskId}|{n.Data.ShotTitle}|{n.Data.DurationSeconds}|{n.Data.ShotOrder}|{string.Join(",", n.Data.Params.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"))}"));
    }
}
