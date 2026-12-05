using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class AgentTests
{
    private static (WorkspaceFiles Files, string Root) Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-agent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return (new WorkspaceFiles(root), root);
    }

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task Session_CreateListRenameDelete_Works()
    {
        var (files, root) = Create();
        try
        {
            var store = new AgentSessionStore(files);
            var session = await store.CreateAsync("Thảo luận cảnh 1");
            session.Messages.Add(new AgentMessage { Role = AgentMessageRole.User, Content = "Xin chào" });
            await store.SaveAsync(session);

            var loaded = await store.LoadAsync(session.Id);
            Assert.Equal("Thảo luận cảnh 1", loaded.Title);
            Assert.Equal(AgentMessageRole.User, loaded.Messages[0].Role);
            Assert.Equal("Xin chào", loaded.Messages[0].Content);

            var list = await store.ListAsync();
            Assert.Single(list);

            await store.RenameAsync(session.Id, "Tên mới");
            Assert.Equal("Tên mới", (await store.LoadAsync(session.Id)).Title);

            await store.DeleteAsync(session.Id);
            Assert.Empty(await store.ListAsync());
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task Session_MissingDirectory_ReturnsEmptyList()
    {
        var (files, root) = Create();
        try
        {
            var store = new AgentSessionStore(files);
            Assert.Empty(await store.ListAsync());
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task Session_ChildSessionsAreHiddenFromList_ButRemainLoadable()
    {
        var (files, root) = Create();
        try
        {
            var store = new AgentSessionStore(files);
            var parent = await store.CreateAsync("Parent");
            var child = new AgentSession
            {
                Title = "Child",
                ParentSessionId = parent.Id,
                CreatedUtc = parent.CreatedUtc.AddSeconds(1),
            };
            await store.SaveAsync(child);

            var listed = Assert.Single(await store.ListAsync());
            Assert.Equal(parent.Id, listed.Id);
            var loadedChild = await store.LoadAsync(child.Id);
            Assert.Equal(parent.Id, loadedChild.ParentSessionId);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task Session_LegacyJsonWithoutParentMetadata_LoadsAsParentSession()
    {
        var (files, root) = Create();
        try
        {
            var store = new AgentSessionStore(files);
            await files.MkdirAsync("agents", TestContext.Current.CancellationToken);
            await files.WriteJsonAsync("agents/legacy.json", new
            {
                id = "legacy",
                title = "Legacy session",
                createdUtc = new DateTime(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc),
                messages = Array.Empty<AgentMessage>(),
            }, ct: TestContext.Current.CancellationToken);

            var loaded = await store.LoadAsync("legacy");
            Assert.Null(loaded.ParentSessionId);
            var listed = Assert.Single(await store.ListAsync());
            Assert.Equal("legacy", listed.Id);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void CanvasTools_CreateAndUpdateTextNode_Works()
    {
        var (files, root) = Create();
        try
        {
            var store = new CanvasStore(files);
            var doc = new CanvasDocument();
            var tools = new CanvasTools(store, doc);

            var id = tools.CreateTextNode("cảnh 1: buổi sáng");
            var node = Assert.Single(doc.Nodes);
            Assert.Equal(id, node.Id);
            Assert.Equal("cảnh 1: buổi sáng", node.Data.TextContent);

            tools.UpdateTextNode(id, "nội dung mới");
            Assert.Equal("nội dung mới", node.Data.TextContent);

            var summary = tools.GetCanvasSummary();
            Assert.Contains(id, summary);
            Assert.Contains("text", summary);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void CanvasTools_InvalidInput_Throws()
    {
        var (files, root) = Create();
        try
        {
            var tools = new CanvasTools(new CanvasStore(files), new CanvasDocument());

            Assert.Throws<ArgumentException>(() => tools.CreateTextNode(""));
            Assert.Throws<ArgumentException>(() => tools.UpdateTextNode("missing", "x"));

            var id = tools.CreateTextNode("tạm");
            Assert.Throws<ArgumentException>(() => tools.UpdateTextNode(id, ""));
            Assert.Throws<ArgumentException>(() => tools.UpdateTextNode(id, "   "));

            var imageId = tools.CreateTextNode("tạm");
            var otherDoc = new CanvasDocument();
            var otherStore = new CanvasStore(files);
            var otherTools = new CanvasTools(otherStore, otherDoc);
            otherTools.CreateTextNode("text");
            var imageNode = otherStore.AddNode(otherDoc, CanvasNodeType.Image, 0, 0);
            Assert.Throws<ArgumentException>(() => otherTools.UpdateTextNode(imageNode.Id, "not text"));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task WorkspaceTools_WriteThenRead_AndPathGuard()
    {
        var (files, root) = Create();
        try
        {
            var tools = new WorkspaceTools(files);

            await tools.WriteWorkspaceFile("note.txt", "nội dung ghi chú");
            Assert.Equal("nội dung ghi chú", await tools.ReadWorkspaceFile("note.txt"));

            await Assert.ThrowsAsync<ArgumentException>(() => tools.ReadWorkspaceFile("../outside.txt"));
            await Assert.ThrowsAsync<ArgumentException>(() => tools.WriteWorkspaceFile("../outside.txt", "x"));

            // exclusive by default: second write of the same file fails
            await Assert.ThrowsAsync<IOException>(() => tools.WriteWorkspaceFile("note.txt", "khác"));
            await tools.WriteWorkspaceFile("note.txt", "ghi đè", overwrite: true);
            Assert.Equal("ghi đè", await tools.ReadWorkspaceFile("note.txt"));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task MemoryTools_RememberRecall_AcrossInstances()
    {
        var (files, root) = Create();
        try
        {
            var session1 = new MemoryTools(files);
            await session1.Remember("user_preference", "phong cách anime");

            var session2 = new MemoryTools(files);
            Assert.Equal("phong cách anime", await session2.Recall("user_preference"));
            Assert.Null(await session2.Recall("missing_key"));

            await Assert.ThrowsAsync<ArgumentException>(() => session1.Remember("", "x"));
        }
        finally { Cleanup(root); }
    }
}
