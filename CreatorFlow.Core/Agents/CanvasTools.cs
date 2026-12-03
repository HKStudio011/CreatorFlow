using System.ComponentModel;
using System.Text.Json;
using CreatorFlow.Core.Canvas;

namespace CreatorFlow.Core.Agents;

/// <summary>
/// Tools the LLM can call to inspect and modify the currently open canvas.
/// All operations go through <see cref="CanvasStore"/> on the shared
/// <see cref="CanvasDocument"/> so the UI sees the same changes.
/// </summary>
public sealed class CanvasTools
{
    private readonly CanvasStore _store;
    private readonly CanvasDocument _document;

    /// <summary>Binds the tools to the store and the shared canvas document.</summary>
    public CanvasTools(CanvasStore store, CanvasDocument document)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(document);
        _store = store;
        _document = document;
    }

    /// <summary>Returns a summary of the current canvas (nodes with id/type/position/content and edges).</summary>
    [Description("Returns a summary of the current canvas: nodes (id, type, position, text/asset) and edges (source, target).")]
    public string GetCanvasSummary()
    {
        var nodes = _document.Nodes.Select(n => new
        {
            id = n.Id,
            type = n.Type.ToString(),
            x = n.X,
            y = n.Y,
            text = n.Data.TextContent,
            asset = n.Data.AssetPath,
        });
        var edges = _document.Edges.Select(e => new { source = e.Source, target = e.Target });
        return JsonSerializer.Serialize(new { nodes, edges });
    }

    /// <summary>Creates a new text node with the given content and returns its id.</summary>
    [Description("Creates a new text node on the canvas with the given content. Returns the new node id.")]
    public string CreateTextNode(
        [Description("Text content of the node")] string content,
        [Description("X position on the canvas (default 80)")] double x = 80,
        [Description("Y position on the canvas (default 80)")] double y = 80)
    {
        if (string.IsNullOrWhiteSpace(content))
            throw new ArgumentException("Content must not be empty.", nameof(content));

        var node = _store.AddNode(_document, CanvasNodeType.Text, x, y);
        node.Data.TextContent = content;
        return node.Id;
    }

    /// <summary>Updates the text content of an existing text node and returns "ok".</summary>
    [Description("Updates the text content of an existing text node. Returns 'ok' when updated.")]
    public string UpdateTextNode(
        [Description("Id of the text node to update")] string id,
        [Description("New text content")] string content)
    {
        var node = _document.Nodes.FirstOrDefault(n => n.Id == id)
            ?? throw new ArgumentException($"Text node '{id}' not found.", nameof(id));
        if (node.Type != CanvasNodeType.Text)
            throw new ArgumentException($"Node '{id}' is not a text node.", nameof(id));
        if (string.IsNullOrWhiteSpace(content))
            throw new ArgumentException("Content must not be empty.", nameof(content));

        node.Data.TextContent = content;
        return "ok";
    }
}
