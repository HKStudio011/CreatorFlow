using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class CanvasStoreTests
{
    private static (CanvasStore Store, WorkspaceFiles Files, string Root) Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-canvas-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var files = new WorkspaceFiles(root);
        return (new CanvasStore(files), files, root);
    }

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task SaveLoad_RoundtripsNodesEdgesPositionsContent()
    {
        var (store, files, root) = Create();
        try
        {
            var doc = new CanvasDocument();
            var text = store.AddNode(doc, CanvasNodeType.Text, x: 120, y: 240);
            text.Data.TextContent = "cảnh 1";
            var image = store.AddNode(doc, CanvasNodeType.Image, x: 400, y: 80);
            image.Data.AssetPath = "assets/photo.png";
            store.AddEdge(doc, text.Id, image.Id);
            await store.SaveAsync(doc);

            var loaded = await store.LoadAsync();

            Assert.Equal(2, loaded.Nodes.Count);
            var loadedText = loaded.Nodes.Single(n => n.Id == text.Id);
            Assert.Equal(120, loadedText.X);
            Assert.Equal(240, loadedText.Y);
            Assert.Equal("cảnh 1", loadedText.Data.TextContent);
            var loadedImage = loaded.Nodes.Single(n => n.Id == image.Id);
            Assert.Equal("assets/photo.png", loadedImage.Data.AssetPath);
            var edge = Assert.Single(loaded.Edges);
            Assert.Equal(text.Id, edge.Source);
            Assert.Equal(image.Id, edge.Target);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task SaveLoad_GenerationNode_RoundtripsPromptWorkflowParamsAndTaskId()
    {
        var (store, _, root) = Create();
        try
        {
            var doc = new CanvasDocument();
            var node = store.AddNode(doc, CanvasNodeType.ImageGeneration, 80, 100);
            node.Data.Prompt = "phố cổ sau cơn mưa";
            node.Data.Workflow = "text2img";
            node.Data.TaskId = "task-123";
            node.Data.Params["seed"] = "42";
            await store.SaveAsync(doc);

            var loaded = await store.LoadAsync();

            var loadedNode = Assert.Single(loaded.Nodes);
            Assert.Equal(CanvasNodeType.ImageGeneration, loadedNode.Type);
            Assert.Equal("phố cổ sau cơn mưa", loadedNode.Data.Prompt);
            Assert.Equal("text2img", loadedNode.Data.Workflow);
            Assert.Equal("task-123", loadedNode.Data.TaskId);
            Assert.Equal("42", loadedNode.Data.Params["seed"]);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task SaveLoad_ShotNode_RoundtripsStoryboardMetadata()
    {
        var (store, _, root) = Create();
        try
        {
            var doc = new CanvasDocument();
            var node = store.AddNode(doc, CanvasNodeType.Shot, 80, 80);
            node.Data.ShotTitle = "Bình minh phố cổ";
            node.Data.TextContent = "Đường phố thức dậy trong nắng sớm.";
            node.Data.Prompt = "phố cổ lúc bình minh, ánh sáng điện ảnh";
            node.Data.DurationSeconds = 4.5;
            node.Data.ShotOrder = 2;
            await store.SaveAsync(doc);

            var raw = await File.ReadAllTextAsync(
                Path.Combine(root, "canvas.json"), TestContext.Current.CancellationToken);
            var loaded = await store.LoadAsync();

            Assert.Contains("\"type\": \"shot\"", raw);
            var loadedNode = Assert.Single(loaded.Nodes);
            Assert.Equal(CanvasNodeType.Shot, loadedNode.Type);
            Assert.Equal("Bình minh phố cổ", loadedNode.Data.ShotTitle);
            Assert.Equal("Đường phố thức dậy trong nắng sớm.", loadedNode.Data.TextContent);
            Assert.Equal("phố cổ lúc bình minh, ánh sáng điện ảnh", loadedNode.Data.Prompt);
            Assert.Equal(4.5, loadedNode.Data.DurationSeconds);
            Assert.Equal(2, loadedNode.Data.ShotOrder);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task Load_MissingFile_ReturnsEmptyDocument()
    {
        var (store, _, root) = Create();
        try
        {
            var doc = await store.LoadAsync();
            Assert.Empty(doc.Nodes);
            Assert.Empty(doc.Edges);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task Load_BrokenJson_ThrowsJsonException()
    {
        var (store, _, root) = Create();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "canvas.json"), "{not json");
            await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => store.LoadAsync());
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void RemoveNode_AlsoRemovesConnectedEdges()
    {
        var (store, _, root) = Create();
        try
        {
            var doc = new CanvasDocument();
            var a = store.AddNode(doc, CanvasNodeType.Text, 0, 0);
            var b = store.AddNode(doc, CanvasNodeType.Text, 100, 100);
            var c = store.AddNode(doc, CanvasNodeType.Text, 200, 200);
            store.AddEdge(doc, a.Id, b.Id);
            store.AddEdge(doc, b.Id, c.Id);
            store.AddEdge(doc, a.Id, c.Id);

            store.RemoveNode(doc, b.Id);

            Assert.Equal(2, doc.Nodes.Count);
            var edge = Assert.Single(doc.Edges);
            Assert.Equal(a.Id, edge.Source);
            Assert.Equal(c.Id, edge.Target);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void AddEdge_DuplicateOrMissingNode_Throws()
    {
        var (store, _, root) = Create();
        try
        {
            var doc = new CanvasDocument();
            var a = store.AddNode(doc, CanvasNodeType.Text, 0, 0);

            Assert.Throws<ArgumentException>(() => store.AddEdge(doc, a.Id, "missing"));
            Assert.Throws<ArgumentException>(() => store.AddEdge(doc, a.Id, a.Id));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task AddAsset_CopiesIntoAssets_ExclusiveCreate()
    {
        var (store, files, root) = Create();
        var source = Path.Combine(Path.GetTempPath(), "cf-src-" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            await File.WriteAllTextAsync(source, "png-bytes");
            var assetPath = await store.AddAssetAsync(source);

            Assert.Equal("assets/" + Path.GetFileName(source), assetPath);
            Assert.True(File.Exists(Path.Combine(root, "assets", Path.GetFileName(source))));

            // Second add of the same name must not overwrite.
            await File.WriteAllTextAsync(source, "different-bytes");
            await Assert.ThrowsAsync<IOException>(() => store.AddAssetAsync(source));
            Assert.Equal("png-bytes", await File.ReadAllTextAsync(Path.Combine(root, "assets", Path.GetFileName(source))));
        }
        finally
        {
            Cleanup(root);
            if (File.Exists(source)) File.Delete(source);
        }
    }

    [Fact]
    public async Task AddAsset_MissingSource_Throws()
    {
        var (store, _, root) = Create();
        try
        {
            await Assert.ThrowsAsync<FileNotFoundException>(
                () => store.AddAssetAsync("/nonexistent/file.png"));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task SaveLoad_NodeType_SerializedAsString()
    {
        var (store, _, root) = Create();
        try
        {
            var doc = new CanvasDocument();
            store.AddNode(doc, CanvasNodeType.Text, 10, 20);
            store.AddNode(doc, CanvasNodeType.Image, 40, 60);
            await store.SaveAsync(doc);

            var raw = await File.ReadAllTextAsync(Path.Combine(root, "canvas.json"));
            Assert.Contains("\"type\": \"text\"", raw);
            Assert.Contains("\"type\": \"image\"", raw);
            Assert.DoesNotContain("\"type\": 0", raw);

            var loaded = await store.LoadAsync();
            Assert.Equal(CanvasNodeType.Text, loaded.Nodes[0].Type);
            Assert.Equal(CanvasNodeType.Image, loaded.Nodes[1].Type);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void AddEdge_Duplicate_Throws()
    {
        var (store, _, root) = Create();
        try
        {
            var doc = new CanvasDocument();
            var a = store.AddNode(doc, CanvasNodeType.Text, 0, 0);
            var b = store.AddNode(doc, CanvasNodeType.Text, 50, 50);
            store.AddEdge(doc, a.Id, b.Id);

            Assert.Throws<ArgumentException>(() => store.AddEdge(doc, a.Id, b.Id));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task AddAsset_SymlinkAssetsDir_Rejected()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (store, _, root) = Create();
        var outside = Path.Combine(Path.GetTempPath(), "cf-assets-out-" + Guid.NewGuid().ToString("N"));
        var link = Path.Combine(root, "assets");
        var source = Path.Combine(Path.GetTempPath(), "cf-asset-src-" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            Directory.CreateDirectory(outside);
            await File.WriteAllTextAsync(source, "x");
            var psi = new System.Diagnostics.ProcessStartInfo("cmd", $"/c mklink /J \"{link}\" \"{outside}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            System.Diagnostics.Process.Start(psi)!.WaitForExit();
            if (!Directory.Exists(link)) return;

            await Assert.ThrowsAsync<ArgumentException>(() => store.AddAssetAsync(source));
            Assert.Empty(Directory.GetFiles(outside));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            Cleanup(root);
            if (Directory.Exists(outside)) Directory.Delete(outside, recursive: true);
            if (File.Exists(source)) File.Delete(source);
        }
    }
}
