using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.Storyboard;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class StoryboardApplyServiceTests
{
    private static (CanvasStore Store, string Root) CreateStore()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-storyboard-apply-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return (new CanvasStore(new WorkspaceFiles(root)), root);
    }

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private static StoryboardShot Shot(
        string title, string description, string prompt, double durationSeconds, int order) => new()
    {
        Title = title,
        Description = description,
        Prompt = prompt,
        DurationSeconds = durationSeconds,
        ShotOrder = order,
    };

    private static StoryboardDraft PendingDraft(params StoryboardShot[] shots) => new()
    {
        Id = "draft-1",
        Status = StoryboardStatus.Pending,
        Shots = shots.ToList(),
    };

    [Fact]
    public void Apply_PendingDraft_CreatesPositionedShotChain()
    {
        var (store, root) = CreateStore();
        try
        {
            var draft = PendingDraft(
                Shot("Hành động", "Nhân vật đi qua ngã tư.", "theo chân nhân vật", 4.5, 1),
                Shot("Mở đầu", "Phố cổ lúc bình minh.", "toàn cảnh phố cổ", 2.5, 0),
                Shot("Kết", "Nắng lên trên mái ngói.", "cận cảnh mái ngói", 3.25, 2));
            var document = new CanvasDocument();
            var service = new StoryboardApplyService();

            var nodes = service.Apply(draft, document, store);

            Assert.Equal(StoryboardStatus.Applied, draft.Status);
            Assert.NotNull(draft.AppliedUtc);
            Assert.Equal(3, document.Nodes.Count);
            Assert.Collection(nodes,
                node =>
                {
                    Assert.Equal(CanvasNodeType.Shot, node.Type);
                    Assert.Equal(80, node.X);
                    Assert.Equal(80, node.Y);
                    Assert.Equal("Mở đầu", node.Data.ShotTitle);
                    Assert.Equal("Phố cổ lúc bình minh.", node.Data.TextContent);
                    Assert.Equal("toàn cảnh phố cổ", node.Data.Prompt);
                    Assert.Equal(2.5, node.Data.DurationSeconds);
                    Assert.Equal(0, node.Data.ShotOrder);
                },
                node =>
                {
                    Assert.Equal(400, node.X);
                    Assert.Equal(80, node.Y);
                    Assert.Equal("Hành động", node.Data.ShotTitle);
                    Assert.Equal("Nhân vật đi qua ngã tư.", node.Data.TextContent);
                    Assert.Equal("theo chân nhân vật", node.Data.Prompt);
                    Assert.Equal(4.5, node.Data.DurationSeconds);
                    Assert.Equal(1, node.Data.ShotOrder);
                },
                node =>
                {
                    Assert.Equal(720, node.X);
                    Assert.Equal(80, node.Y);
                    Assert.Equal("Kết", node.Data.ShotTitle);
                    Assert.Equal("Nắng lên trên mái ngói.", node.Data.TextContent);
                    Assert.Equal("cận cảnh mái ngói", node.Data.Prompt);
                    Assert.Equal(3.25, node.Data.DurationSeconds);
                    Assert.Equal(2, node.Data.ShotOrder);
                });
            Assert.Equal(2, document.Edges.Count);
            Assert.Equal(nodes[0].Id, document.Edges[0].Source);
            Assert.Equal(nodes[1].Id, document.Edges[0].Target);
            Assert.Equal(nodes[1].Id, document.Edges[1].Source);
            Assert.Equal(nodes[2].Id, document.Edges[1].Target);
            Assert.False(File.Exists(Path.Combine(root, "canvas.json")));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Apply_ReplacesOnlyExistingShotsAndTheirEdges()
    {
        var (store, root) = CreateStore();
        try
        {
            var document = new CanvasDocument();
            var text = store.AddNode(document, CanvasNodeType.Text, 10, 20);
            text.Data.TextContent = "ghi chú giữ nguyên";
            var image = store.AddNode(document, CanvasNodeType.Image, 500, 20);
            image.Data.AssetPath = "assets/keep.png";
            var oldShotA = store.AddNode(document, CanvasNodeType.Shot, 80, 80);
            var oldShotB = store.AddNode(document, CanvasNodeType.Shot, 400, 80);
            var preservedEdge = store.AddEdge(document, text.Id, image.Id);
            store.AddEdge(document, oldShotA.Id, oldShotB.Id);
            store.AddEdge(document, text.Id, oldShotA.Id);
            store.AddEdge(document, oldShotB.Id, image.Id);
            var draft = PendingDraft(Shot("Shot mới", "Mô tả mới", "Prompt mới", 5, 0));
            var service = new StoryboardApplyService();

            var newShot = Assert.Single(service.Apply(draft, document, store));

            Assert.Equal(3, document.Nodes.Count);
            Assert.Same(text, document.Nodes.Single(node => node.Id == text.Id));
            Assert.Same(image, document.Nodes.Single(node => node.Id == image.Id));
            Assert.Same(newShot, document.Nodes.Single(node => node.Type == CanvasNodeType.Shot));
            Assert.DoesNotContain(document.Nodes, node => node.Id == oldShotA.Id || node.Id == oldShotB.Id);
            var remainingEdge = Assert.Single(document.Edges);
            Assert.Same(preservedEdge, remainingEdge);
            Assert.Equal(text.Id, remainingEdge.Source);
            Assert.Equal(image.Id, remainingEdge.Target);
        }
        finally { Cleanup(root); }
    }

    [Theory]
    [InlineData(StoryboardStatus.Invalid)]
    [InlineData(StoryboardStatus.Stale)]
    [InlineData(StoryboardStatus.Applied)]
    [InlineData(StoryboardStatus.Cancelled)]
    public void Apply_NonPendingDraft_ThrowsAndLeavesCanvasUnchanged(StoryboardStatus status)
    {
        var (store, root) = CreateStore();
        try
        {
            var document = new CanvasDocument();
            var text = store.AddNode(document, CanvasNodeType.Text, 10, 20);
            var oldShot = store.AddNode(document, CanvasNodeType.Shot, 80, 80);
            var edge = store.AddEdge(document, text.Id, oldShot.Id);
            var draft = PendingDraft(Shot("Shot mới", "Mô tả mới", "Prompt mới", 5, 0));
            draft.Status = status;
            var service = new StoryboardApplyService();

            Assert.Throws<InvalidOperationException>(() => service.Apply(draft, document, store));

            Assert.Equal(2, document.Nodes.Count);
            Assert.Same(text, document.Nodes[0]);
            Assert.Same(oldShot, document.Nodes[1]);
            Assert.Same(edge, Assert.Single(document.Edges));
            Assert.Equal(status, draft.Status);
        }
        finally { Cleanup(root); }
    }
}
