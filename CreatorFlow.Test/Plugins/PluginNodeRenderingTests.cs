using System.Text.Json.Nodes;
using Blazor.Diagrams;
using Blazor.Diagrams.Components;
using Blazor.Diagrams.Components.Renderers;
using Bunit;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.FileHandlers;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Workspace;
using CreatorFlow.UI.Components.Canvas;
using CreatorFlow.UI.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using TestContext = Xunit.TestContext;

namespace CreatorFlow.Test.Plugins;

public sealed class PluginNodeRenderingTests
{
    private const string PluginId = "sample.cfnote";
    private static readonly string SamplePackage = Path.Combine(AppContext.BaseDirectory, "sample.cfnote");

    [Fact]
    public void PluginNodeFields_AllBuiltInTypes_EditValuesAndPreserveUnknownProperties()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.ComponentFactories.AddStub<PortRenderer>();
        var schema = new PluginNodeDefinition(
            "everything",
            3,
            "<b>All fields</b>",
            [
                Field("text", "text"),
                Field("multiline", "multiline"),
                Field("number", "number"),
                Field("boolean", "boolean"),
                Field("select", "select", "one", "two"),
                Field("asset_path", "assetPath", Required: false),
            ]);
        var node = new CanvasNode
        {
            Type = CanvasNodeType.Plugin,
            Data = new CanvasNodeData
            {
                PluginType = "test:everything",
                PluginSchemaVersion = 3,
                PluginProperties = new JsonObject
                {
                    ["text"] = "old text",
                    ["multiline"] = "old lines",
                    ["number"] = 1.25,
                    ["boolean"] = false,
                    ["select"] = "one",
                    ["asset_path"] = "assets/old.cfnote",
                    ["future"] = new JsonObject { ["keep"] = "<script>not markup</script>" },
                },
            },
        };
        var model = new CanvasNodeModel(node, schema);

        var fragment = context.Render<CanvasNodeWidget>(parameters => parameters.Add(p => p.Node, model));

        Assert.Contains("&lt;b&gt;All fields&lt;/b&gt;", fragment.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>All fields</b>", fragment.Markup, StringComparison.Ordinal);
        Assert.Equal(6, fragment.FindAll("[data-field-id]").Count);
        fragment.Find("[data-field-id='text']").Input("new text");
        fragment.Find("[data-field-id='multiline']").Input("first\nsecond");
        fragment.Find("[data-field-id='number']").Change("42.5");
        fragment.Find("[data-field-id='boolean']").Change(true);
        fragment.Find("[data-field-id='select']").Change("two");
        fragment.Find("[data-field-id='asset_path']").Input("assets/new.cfnote");

        Assert.Equal("new text", node.Data.PluginProperties["text"]!.GetValue<string>());
        Assert.Equal("first\nsecond", node.Data.PluginProperties["multiline"]!.GetValue<string>());
        Assert.Equal(42.5, node.Data.PluginProperties["number"]!.GetValue<double>());
        Assert.True(node.Data.PluginProperties["boolean"]!.GetValue<bool>());
        Assert.Equal("two", node.Data.PluginProperties["select"]!.GetValue<string>());
        Assert.Equal("assets/new.cfnote", node.Data.PluginProperties["asset_path"]!.GetValue<string>());
        Assert.Equal("<script>not markup</script>",
            node.Data.PluginProperties["future"]!.AsObject()["keep"]!.GetValue<string>());
        Assert.DoesNotContain("<script>", fragment.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void CanvasNodeWidget_MissingOrIncompatibleSchema_IsReadOnlyUnavailable()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.ComponentFactories.AddStub<PortRenderer>();
        var node = new CanvasNode
        {
            Type = CanvasNodeType.Plugin,
            Data = new CanvasNodeData
            {
                PluginType = "missing.plugin:note",
                PluginSchemaVersion = 2,
                PluginProperties = new JsonObject { ["body"] = "do not overwrite" },
            },
        };
        var incompatible = new PluginNodeDefinition(
            "note", 1, "Note", [Field("body", "text")]);
        var model = new CanvasNodeModel(node, incompatible);

        var fragment = context.Render<CanvasNodeWidget>(parameters => parameters.Add(p => p.Node, model));

        Assert.Null(model.PluginSchema);
        Assert.Contains("missing.plugin:note", fragment.Find(".cf-plugin-unavailable").TextContent,
            StringComparison.Ordinal);
        Assert.Empty(fragment.FindAll("[data-field-id]"));
        Assert.Equal("do not overwrite", node.Data.PluginProperties["body"]!.GetValue<string>());
    }

    [Fact]
    public async Task CanvasPage_AddEditReloadUnloadAndRestorePluginNode()
    {
        await using var harness = new PageHarness();
        await harness.CreateProjectAsync();
        await harness.Catalog.LoadAsync(SamplePackage, TestContext.Current.CancellationToken);
        var page = harness.Render();

        page.Find("button[data-plugin-type='sample.cfnote:note']").Click();
        page.WaitForAssertion(() => Assert.NotNull(page.Find("[data-field-id='body']")));
        page.Find("[data-field-id='body']").Input("hello plugin");
        page.Find("[data-field-id='asset_path']").Input("assets/hello.cfnote");
        harness.Save(page);

        var store = new CanvasStore(harness.Projects.OpenProject("demo"));
        var saved = await store.LoadAsync();
        var plugin = Assert.Single(saved.Nodes, node => node.Type == CanvasNodeType.Plugin);
        plugin.X = 123;
        plugin.Y = 234;
        plugin.Data.PluginProperties["future"] = new JsonObject { ["keep"] = "unknown" };
        var text = store.AddNode(saved, CanvasNodeType.Text, 400, 200);
        text.Data.TextContent = "edge target";
        store.AddEdge(saved, plugin.Id, text.Id);
        await store.SaveAsync(saved);

        var reloaded = harness.Render();
        reloaded.WaitForAssertion(() =>
            Assert.Equal("hello plugin", reloaded.Find("[data-field-id='body']").GetAttribute("value")));

        _ = await harness.Catalog.UnloadAsync(PluginId, TestContext.Current.CancellationToken);

        reloaded.WaitForAssertion(() =>
        {
            Assert.Contains("sample.cfnote:note",
                reloaded.Find(".cf-plugin-unavailable").TextContent, StringComparison.Ordinal);
            Assert.Empty(reloaded.FindAll("[data-field-id]"));
        });
        harness.Save(reloaded);
        var afterUnavailableSave = await store.LoadAsync();
        var preserved = Assert.Single(afterUnavailableSave.Nodes, node => node.Type == CanvasNodeType.Plugin);
        Assert.Equal(123, preserved.X);
        Assert.Equal(234, preserved.Y);
        Assert.Equal("hello plugin", preserved.Data.PluginProperties["body"]!.GetValue<string>());
        Assert.Equal("assets/hello.cfnote", preserved.Data.PluginProperties["asset_path"]!.GetValue<string>());
        Assert.Equal("unknown", preserved.Data.PluginProperties["future"]!.AsObject()["keep"]!.GetValue<string>());
        var edge = Assert.Single(afterUnavailableSave.Edges);
        Assert.Equal(preserved.Id, edge.Source);
        Assert.Equal(text.Id, edge.Target);

        await harness.Catalog.LoadAsync(SamplePackage, TestContext.Current.CancellationToken);

        reloaded.WaitForAssertion(() =>
            Assert.Equal("hello plugin", reloaded.Find("[data-field-id='body']").GetAttribute("value")));
    }

    private static PluginFieldDefinition Field(
        string id, string type, params string[] options) => new(id, type, id, Required: true, options);

    private static PluginFieldDefinition Field(
        string id, string type, bool Required) => new(id, type, id, Required, []);

    private sealed class DiagramCanvasStub : ComponentBase
    {
        [CascadingParameter]
        public BlazorDiagram? Diagram { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            foreach (var model in Diagram?.Nodes.OfType<CanvasNodeModel>() ?? [])
            {
                builder.OpenComponent<CanvasNodeWidget>(0);
                builder.AddAttribute(1, nameof(CanvasNodeWidget.Node), model);
                builder.CloseComponent();
            }
        }
    }

    private sealed class PageHarness : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(
            Path.GetTempPath(), "cf-plugin-node-page-" + Guid.NewGuid().ToString("N"));

        public PageHarness()
        {
            Projects = new ProjectStore(Path.Combine(_root, "workspace"));
            Catalog = new PluginCatalog(TimeSpan.FromMilliseconds(50));
            Context = new BunitContext();
            Context.JSInterop.Mode = JSRuntimeMode.Loose;
            Context.Services.AddSingleton(Projects);
            Context.Services.AddSingleton(Catalog);
            Context.Services.AddSingleton(new FileHandlerRegistry(Catalog));
            Context.ComponentFactories.AddStub<AgentChat>();
            Context.ComponentFactories.Add<DiagramCanvas, DiagramCanvasStub>();
        }

        public ProjectStore Projects { get; }
        public PluginCatalog Catalog { get; }
        public BunitContext Context { get; }

        public async Task CreateProjectAsync() => _ = await Projects.CreateProjectAsync("demo");

        public IRenderedComponent<Canvas> Render()
        {
            var page = Context.Render<Canvas>(parameters => parameters.Add(p => p.ProjectName, "demo"));
            page.WaitForAssertion(() => Assert.False(page.Find(".cf-btn-primary").HasAttribute("disabled")));
            return page;
        }

        public void Save(IRenderedComponent<Canvas> page)
        {
            page.Find(".cf-btn-primary").Click();
            page.WaitForAssertion(() => Assert.Contains("Đã lưu lúc", page.Markup, StringComparison.Ordinal));
        }

        public async ValueTask DisposeAsync()
        {
            Context.Dispose();
            _ = await Catalog.UnloadAsync(PluginId);
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }
}
