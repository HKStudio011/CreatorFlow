using System.Text.Json.Nodes;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test.Plugins;

public sealed class PluginNodePersistenceTests
{
    private const string PluginId = "sample.cfnote";
    private static readonly string SamplePackage = Path.Combine(AppContext.BaseDirectory, "sample.cfnote");

    [Fact]
    public async Task CanvasStore_AllPluginFieldTypesAndUnknownProperties_RoundTrip()
    {
        await using var fixture = new CanvasFixture();
        var document = new CanvasDocument();
        var plugin = fixture.Store.AddPluginNode(document, "sample.cfnote:everything", 7, 12.5, -4);
        var expected = new JsonObject
        {
            ["text"] = "short",
            ["multiline"] = "first\nsecond",
            ["number"] = 12.5,
            ["boolean"] = true,
            ["select"] = "second",
            ["asset_path"] = "assets/example.cfnote",
            ["future"] = new JsonObject
            {
                ["nested"] = new JsonArray("keep", 3, false),
            },
        };
        plugin.Data.PluginProperties = (JsonObject)expected.DeepClone();
        var text = fixture.Store.AddNode(document, CanvasNodeType.Text, 400, 200);
        text.Data.TextContent = "built-in stays unchanged";
        fixture.Store.AddEdge(document, plugin.Id, text.Id);
        await fixture.Store.SaveAsync(document);

        var loaded = await fixture.Store.LoadAsync();

        var loadedPlugin = Assert.Single(loaded.Nodes, node => node.Type == CanvasNodeType.Plugin);
        Assert.Equal("sample.cfnote:everything", loadedPlugin.Data.PluginType);
        Assert.Equal(7, loadedPlugin.Data.PluginSchemaVersion);
        Assert.Equal(12.5, loadedPlugin.X);
        Assert.Equal(-4, loadedPlugin.Y);
        Assert.True(JsonNode.DeepEquals(expected, loadedPlugin.Data.PluginProperties));
        Assert.Equal("assets/example.cfnote", loadedPlugin.Data.PluginProperties["asset_path"]!.GetValue<string>());
        Assert.Equal("built-in stays unchanged", Assert.Single(loaded.Nodes, node => node.Type == CanvasNodeType.Text).Data.TextContent);
        var edge = Assert.Single(loaded.Edges);
        Assert.Equal(plugin.Id, edge.Source);
        Assert.Equal(text.Id, edge.Target);
    }

    [Fact]
    public async Task CanvasStore_MissingPlugin_RoundTripsRawNodeWithoutDataLoss()
    {
        await using var fixture = new CanvasFixture();
        const string raw = """
        {
          "nodes": [
            {
              "id": "plugin-node",
              "type": "plugin",
              "x": 123.25,
              "y": 456.5,
              "data": {
                "pluginType": "missing.plugin:future-node",
                "pluginSchemaVersion": 99,
                "pluginProperties": {
                  "body": "keep me",
                  "asset_path": "assets/missing.cfnote",
                  "future": { "unknown": [1, "two", true] }
                }
              }
            },
            {
              "id": "text-node",
              "type": "text",
              "x": 10,
              "y": 20,
              "data": { "textContent": "edge target" }
            }
          ],
          "edges": [
            { "id": "edge-1", "source": "plugin-node", "target": "text-node" }
          ]
        }
        """;
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Root, "canvas.json"), raw, TestContext.Current.CancellationToken);

        var loaded = await fixture.Store.LoadAsync();
        await fixture.Store.SaveAsync(loaded);
        var reloaded = await fixture.Store.LoadAsync();

        var node = Assert.Single(reloaded.Nodes, candidate => candidate.Id == "plugin-node");
        Assert.Equal(CanvasNodeType.Plugin, node.Type);
        Assert.Equal("missing.plugin:future-node", node.Data.PluginType);
        Assert.Equal(99, node.Data.PluginSchemaVersion);
        Assert.Equal(123.25, node.X);
        Assert.Equal(456.5, node.Y);
        Assert.Equal("keep me", node.Data.PluginProperties["body"]!.GetValue<string>());
        Assert.Equal("assets/missing.cfnote", node.Data.PluginProperties["asset_path"]!.GetValue<string>());
        Assert.Equal("two", node.Data.PluginProperties["future"]!.AsObject()["unknown"]![1]!.GetValue<string>());
        var edge = Assert.Single(reloaded.Edges);
        Assert.Equal("plugin-node", edge.Source);
        Assert.Equal("text-node", edge.Target);
    }

    [Fact]
    public async Task PluginCanvasAdapter_CreateAndUpdate_EnforcePropertiesAndCloneJson()
    {
        await using var fixture = new CanvasFixture();
        await fixture.Catalog.LoadAsync(SamplePackage, TestContext.Current.CancellationToken);
        var adapter = fixture.CreateAdapter("sample.cfnote");
        var missingRequired = new JsonObject { ["asset_path"] = "assets/no-body.cfnote" };
        var invalidText = new JsonObject { ["body"] = 42 };

        var missingError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            adapter.CreateNodeAsync("note", missingRequired, TestContext.Current.CancellationToken));
        var invalidError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            adapter.CreateNodeAsync("note", invalidText, TestContext.Current.CancellationToken));
        Assert.Equal("plugin_properties_invalid", missingError.Message);
        Assert.Equal("plugin_properties_invalid", invalidError.Message);
        Assert.Empty(fixture.Document.Nodes);

        var properties = new JsonObject
        {
            ["body"] = "created",
            ["asset_path"] = "assets/created.cfnote",
            ["future"] = new JsonObject { ["keep"] = true },
        };
        var id = await adapter.CreateNodeAsync("note", properties, TestContext.Current.CancellationToken);
        properties["body"] = "caller mutation";

        var node = Assert.Single(fixture.Document.Nodes);
        Assert.Equal(id, node.Id);
        Assert.Equal(CanvasNodeType.Plugin, node.Type);
        Assert.Equal("sample.cfnote:note", node.Data.PluginType);
        Assert.Equal(1, node.Data.PluginSchemaVersion);
        Assert.Equal("created", node.Data.PluginProperties["body"]!.GetValue<string>());

        var replacement = new JsonObject
        {
            ["body"] = "updated",
            ["future"] = new JsonObject { ["replacement"] = "retained" },
        };
        await adapter.UpdateNodeAsync(id, replacement, TestContext.Current.CancellationToken);
        replacement["body"] = "later caller mutation";

        Assert.Equal("updated", node.Data.PluginProperties["body"]!.GetValue<string>());
        Assert.Null(node.Data.PluginProperties["asset_path"]);
        Assert.Equal("retained", node.Data.PluginProperties["future"]!.AsObject()["replacement"]!.GetValue<string>());
        var invalidUpdate = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            adapter.UpdateNodeAsync(id, new JsonObject { ["body"] = "valid", ["asset_path"] = false },
                TestContext.Current.CancellationToken));
        Assert.Equal("plugin_properties_invalid", invalidUpdate.Message);
        Assert.Equal("updated", node.Data.PluginProperties["body"]!.GetValue<string>());
    }

    [Fact]
    public async Task PluginCanvasAdapter_RejectsBuiltInOtherPluginUnavailableAndIncompatibleNodes()
    {
        await using var fixture = new CanvasFixture();
        await fixture.Catalog.LoadAsync(SamplePackage, TestContext.Current.CancellationToken);
        var adapter = fixture.CreateAdapter("sample.cfnote");
        var otherAdapter = fixture.CreateAdapter("other.plugin");
        var builtIn = fixture.Store.AddNode(fixture.Document, CanvasNodeType.Text, 0, 0);
        builtIn.Data.TextContent = "do not change";
        var other = fixture.Store.AddPluginNode(fixture.Document, "other.plugin:note", 1, 0, 0);
        other.Data.PluginProperties["body"] = "other owner";
        var ownId = await adapter.CreateNodeAsync(
            "note", new JsonObject { ["body"] = "original" }, TestContext.Current.CancellationToken);
        var update = new JsonObject { ["body"] = "attack" };

        foreach (var id in new[] { builtIn.Id, other.Id })
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                adapter.UpdateNodeAsync(id, update, TestContext.Current.CancellationToken));
            Assert.Equal("plugin_node_forbidden", error.Message);
        }
        Assert.Equal("do not change", builtIn.Data.TextContent);
        Assert.Equal("other owner", other.Data.PluginProperties["body"]!.GetValue<string>());
        var createError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            otherAdapter.CreateNodeAsync("note", new JsonObject { ["body"] = "not owned" },
                TestContext.Current.CancellationToken));
        Assert.Equal("plugin_unavailable", createError.Message);

        var own = fixture.Document.Nodes.Single(node => node.Id == ownId);
        own.Data.PluginSchemaVersion = 2;
        var incompatible = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            adapter.UpdateNodeAsync(ownId, update, TestContext.Current.CancellationToken));
        Assert.Equal("plugin_schema_incompatible", incompatible.Message);
        Assert.Equal("original", own.Data.PluginProperties["body"]!.GetValue<string>());

        own.Data.PluginSchemaVersion = 1;
        await fixture.Catalog.UnloadAsync(PluginId, TestContext.Current.CancellationToken);
        var unavailable = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            adapter.UpdateNodeAsync(ownId, update, TestContext.Current.CancellationToken));
        Assert.Equal("plugin_unavailable", unavailable.Message);
        Assert.Equal("original", own.Data.PluginProperties["body"]!.GetValue<string>());
    }

    private sealed class CanvasFixture : IAsyncDisposable
    {
        public CanvasFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "cf-plugin-node-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Store = new CanvasStore(new WorkspaceFiles(Root));
            Catalog = new PluginCatalog(TimeSpan.FromMilliseconds(50));
        }

        public string Root { get; }
        public CanvasStore Store { get; }
        public CanvasDocument Document { get; } = new();
        public PluginCatalog Catalog { get; }

        public PluginCanvasAdapter CreateAdapter(string pluginId) =>
            new(Catalog, pluginId, Store, Document);

        public async ValueTask DisposeAsync()
        {
            await Catalog.UnloadAsync(PluginId, TestContext.Current.CancellationToken);
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }
}
