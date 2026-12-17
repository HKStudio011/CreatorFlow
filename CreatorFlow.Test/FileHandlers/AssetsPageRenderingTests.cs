using Bunit;
using CreatorFlow.Core.FileHandlers;
using CreatorFlow.Core.Workspace;
using CreatorFlow.PluginSdk;
using CreatorFlow.UI.Components.Pages;
using Microsoft.Extensions.DependencyInjection;

namespace CreatorFlow.Test.FileHandlers;

public sealed class AssetsPageRenderingTests
{
    private const string OnePixelPng =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";

    [Fact]
    public void ServiceCollection_FileHandlerRegistryRegistration_PreservesBuiltInsAndSingleton()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_ => new FileHandlerRegistry());
        using var provider = services.BuildServiceProvider();

        var registry = provider.GetRequiredService<FileHandlerRegistry>();

        Assert.Equal(FilePreviewKind.Image, registry.GetHandler("assets/pixel.png").Kind);
        Assert.Same(registry, provider.GetRequiredService<FileHandlerRegistry>());
    }

    [Fact]
    public async Task Page_UppercaseImageAndVideo_PreserveDataUriAndClipIcon()
    {
        await using var harness = new PageHarness();
        var files = await harness.CreateProjectWithAssetsAsync();
        var ct = Xunit.TestContext.Current.CancellationToken;
        await files.WriteBytesAsync("assets/SCENE.PNG", Convert.FromBase64String(OnePixelPng), false, ct);
        await files.WriteBytesAsync("assets/MOVIE.MP4", [1, 2, 3], false, ct);

        var page = harness.Render();

        page.WaitForAssertion(() =>
        {
            var image = page.Find("img[alt='SCENE.PNG']");
            Assert.Equal($"data:image/png;base64,{OnePixelPng}", image.GetAttribute("src"));
            Assert.Contains("MOVIE.MP4", page.Markup, StringComparison.Ordinal);
            Assert.Contains("Clips", page.Markup, StringComparison.Ordinal);
            Assert.Contains("▶", page.Markup, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Page_UppercaseAudioAsset_RendersAudioIcon()
    {
        await using var harness = new PageHarness();
        var files = await harness.CreateProjectWithAssetsAsync();
        await files.WriteBytesAsync(
            "assets/SOUND.MP3", [1, 2, 3], false, Xunit.TestContext.Current.CancellationToken);

        var page = harness.Render();

        page.WaitForAssertion(() =>
        {
            Assert.Contains("SOUND.MP3", page.Markup, StringComparison.Ordinal);
            Assert.Contains("♫", page.Markup, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData("notes.TXT", "Plain text preview")]
    [InlineData("README.MD", "# Heading\n\n**Markdown stays text**")]
    public async Task Page_UppercaseTextAndMarkdown_RenderBoundedTextPreview(
        string name, string content)
    {
        await using var harness = new PageHarness();
        var files = await harness.CreateProjectWithAssetsAsync();
        await files.WriteAsync(
            $"assets/{name}", content, false, Xunit.TestContext.Current.CancellationToken);

        var page = harness.Render();

        page.WaitForAssertion(() =>
        {
            Assert.Contains(name, page.Markup, StringComparison.Ordinal);
            Assert.Equal(content, Assert.Single(page.FindAll("pre")).TextContent);
        });
        Assert.Empty(page.FindAll("strong"));
    }

    [Fact]
    public async Task Page_OversizeTextAsset_ShowsPreviewErrorInsteadOfContent()
    {
        await using var harness = new PageHarness();
        var files = await harness.CreateProjectWithAssetsAsync();
        await files.WriteAsync(
            "assets/oversize.txt", new string('a', 65_537), false,
            Xunit.TestContext.Current.CancellationToken);

        var page = harness.Render();

        page.WaitForAssertion(() =>
        {
            Assert.Contains("oversize.txt", page.Markup, StringComparison.Ordinal);
            Assert.Contains("preview_too_large", page.Markup, StringComparison.Ordinal);
            Assert.Empty(page.FindAll("pre"));
        });
    }

    [Fact]
    public async Task Page_UnknownAsset_RendersUnsupportedErrorWithoutHidingCard()
    {
        await using var harness = new PageHarness();
        var files = await harness.CreateProjectWithAssetsAsync();
        await files.WriteBytesAsync(
            "assets/mystery.xyz", [1, 2, 3], false, Xunit.TestContext.Current.CancellationToken);

        var page = harness.Render();

        page.WaitForAssertion(() =>
        {
            Assert.Contains("mystery.xyz", page.Markup, StringComparison.Ordinal);
            Assert.Contains("unsupported_extension", page.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("Chưa có asset nào", page.Markup, StringComparison.Ordinal);
        });
    }

    private sealed class PageHarness : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(
            Path.GetTempPath(), "cf-assets-page-" + Guid.NewGuid().ToString("N"));

        public PageHarness()
        {
            Projects = new ProjectStore(Path.Combine(_root, "workspace"));
            Context = new BunitContext();
            Context.Services.AddSingleton(Projects);
            Context.Services.AddSingleton(new FileHandlerRegistry());
        }

        public ProjectStore Projects { get; }
        public BunitContext Context { get; }

        public async Task<WorkspaceFiles> CreateProjectWithAssetsAsync()
        {
            var ct = Xunit.TestContext.Current.CancellationToken;
            _ = await Projects.CreateProjectAsync("demo");
            var files = Projects.OpenProject("demo");
            await files.MkdirAsync("assets", ct);
            return files;
        }

        public IRenderedComponent<Assets> Render() => Context.Render<Assets>();

        public ValueTask DisposeAsync()
        {
            Context.Dispose();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
