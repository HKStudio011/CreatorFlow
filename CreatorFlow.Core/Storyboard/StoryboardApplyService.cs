using CreatorFlow.Core.Canvas;

namespace CreatorFlow.Core.Storyboard;

/// <summary>Applies a reviewed storyboard draft to a canvas in memory.</summary>
public sealed class StoryboardApplyService
{
    /// <summary>
    /// Replaces the canvas's existing shot group with the draft's ordered shots,
    /// connects the new shots into a chain, and marks the draft as applied.
    /// Other nodes and edges between them are preserved. The caller is responsible
    /// for saving the canvas and draft through their stores.
    /// </summary>
    /// <exception cref="InvalidOperationException">The draft is not pending.</exception>
    public IReadOnlyList<CanvasNode> Apply(
        StoryboardDraft draft, CanvasDocument document, CanvasStore store)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(store);
        if (draft.Status != StoryboardStatus.Pending)
            throw new InvalidOperationException($"Only a pending storyboard can be applied; current status is '{draft.Status}'.");

        var nodes = draft.Shots
            .OrderBy(shot => shot.ShotOrder)
            .Select((shot, index) => new CanvasNode
            {
                Type = CanvasNodeType.Shot,
                X = 80 + index * 320,
                Y = 80,
                Data = new CanvasNodeData
                {
                    ShotTitle = shot.Title,
                    TextContent = shot.Description,
                    Prompt = shot.Prompt,
                    DurationSeconds = shot.DurationSeconds,
                    ShotOrder = shot.ShotOrder,
                },
            })
            .ToList();
        var oldShotIds = document.Nodes
            .Where(node => node.Type == CanvasNodeType.Shot)
            .Select(node => node.Id)
            .ToHashSet(StringComparer.Ordinal);

        document.Nodes.RemoveAll(node => node.Type == CanvasNodeType.Shot);
        document.Edges.RemoveAll(edge =>
            oldShotIds.Contains(edge.Source) || oldShotIds.Contains(edge.Target));
        document.Nodes.AddRange(nodes);
        for (var index = 1; index < nodes.Count; index++)
            store.AddEdge(document, nodes[index - 1].Id, nodes[index].Id);

        draft.Status = StoryboardStatus.Applied;
        draft.AppliedUtc = DateTime.UtcNow;
        return nodes;
    }
}
