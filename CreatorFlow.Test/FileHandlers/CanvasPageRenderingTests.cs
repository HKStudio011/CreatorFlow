using Blazor.Diagrams;
using Blazor.Diagrams.Components;
using Bunit;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.FileHandlers;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Workspace;
using CreatorFlow.UI.Components.Canvas;
using CreatorFlow.UI.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;

namespace CreatorFlow.Test.FileHandlers;

public sealed class CanvasPageRenderingTests
{
    private const string OnePixelPng =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
    private const string OnePixelGif = "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==";

    [Theory]
    [InlineData("pixel.png", CanvasNodeType.Image)]
    [InlineData("movie.mp4", CanvasNodeType.Video)]
    [InlineData("sound.mp3", CanvasNodeType.Audio)]
    [InlineData("notes.txt", CanvasNodeType.Text)]
    [InlineData("notes.md", CanvasNodeType.Text)]
    [InlineData("mystery.xyz", CanvasNodeType.Image)]
    public async Task ImportAsset_UsesRegistryNodeType(string fileName, CanvasNodeType expected)
    {
        await using var harness = new PageHarness();
        await harness.CreateProjectAsync();
        var page = harness.Render();
        var content = fileName == "pixel.png"
            ? Convert.FromBase64String(OnePixelPng)
            : "sample"u8.ToArray();

        harness.Upload(page, InputFileContent.CreateFromBinary(content, fileName));
        harness.Save(page);

        var document = await new CanvasStore(harness.Projects.OpenProject("demo")).LoadAsync();
        var node = Assert.Single(document.Nodes);
        Assert.Equal(expected, node.Type);
        Assert.Equal("assets/" + fileName, node.Data.AssetPath);
    }

    [Fact]
    public async Task ImportImage_PreservesDataUriPreview()
    {
        await using var harness = new PageHarness();
        await harness.CreateProjectAsync();
        var page = harness.Render();

        harness.Upload(page, InputFileContent.CreateFromBinary(
            Convert.FromBase64String(OnePixelPng), "pixel.png"));

        page.WaitForAssertion(() =>
        {
            var image = page.Find("img.cf-node-media");
            Assert.Equal("assets/pixel.png", image.GetAttribute("alt"));
            Assert.Equal($"data:image/png;base64,{OnePixelPng}", image.GetAttribute("src"));
        });
    }

    [Fact]
    public async Task ImportGif_KeepsImageNodeWithoutDataUriPreview()
    {
        await using var harness = new PageHarness();
        await harness.CreateProjectAsync();
        var page = harness.Render();

        harness.Upload(page, InputFileContent.CreateFromBinary(
            Convert.FromBase64String(OnePixelGif), "animation.gif"));
        harness.Save(page);

        var document = await new CanvasStore(harness.Projects.OpenProject("demo")).LoadAsync();
        var node = Assert.Single(document.Nodes);
        Assert.Equal(CanvasNodeType.Image, node.Type);
        Assert.Equal("assets/animation.gif", node.Data.AssetPath);
        AssertGifFallback(page);

        var reloaded = harness.Render();
        AssertGifFallback(reloaded);
    }

    private static void AssertGifFallback(IRenderedComponent<Canvas> page)
    {
        page.WaitForAssertion(() =>
        {
            Assert.Empty(page.FindAll("img.cf-node-media"));
            Assert.Equal("assets/animation.gif", page.Find(".cf-node-image small").TextContent);
            Assert.DoesNotContain("data:image/gif;base64", page.Markup, StringComparison.Ordinal);
        });
    }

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
            Path.GetTempPath(), "cf-canvas-page-" + Guid.NewGuid().ToString("N"));

        public PageHarness()
        {
            Projects = new ProjectStore(Path.Combine(_root, "workspace"));
            Context = new BunitContext();
            Context.JSInterop.Mode = JSRuntimeMode.Loose;
            Context.Services.AddSingleton(Projects);
            var plugins = new PluginCatalog();
            Context.Services.AddSingleton(plugins);
            Context.Services.AddSingleton(new FileHandlerRegistry(plugins));
            Context.ComponentFactories.AddStub<AgentChat>();
            Context.ComponentFactories.Add<DiagramCanvas, DiagramCanvasStub>();
        }

        public ProjectStore Projects { get; }
        public BunitContext Context { get; }

        public async Task CreateProjectAsync() =>
            _ = await Projects.CreateProjectAsync("demo");

        public IRenderedComponent<Canvas> Render()
        {
            var page = Context.Render<Canvas>(parameters => parameters.Add(p => p.ProjectName, "demo"));
            page.WaitForAssertion(() => Assert.False(page.Find(".cf-btn-primary").HasAttribute("disabled")));
            return page;
        }

        public void Upload(IRenderedComponent<Canvas> page, InputFileContent content)
        {
            page.FindComponent<InputFile>().UploadFiles(content);
            page.WaitForAssertion(() => Assert.Contains("Đã thêm asset.", page.Markup, StringComparison.Ordinal));
        }

        public void Save(IRenderedComponent<Canvas> page)
        {
            page.Find(".cf-btn-primary").Click();
            page.WaitForAssertion(() => Assert.Contains("Đã lưu lúc", page.Markup, StringComparison.Ordinal));
        }

        public ValueTask DisposeAsync()
        {
            Context.Dispose();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
