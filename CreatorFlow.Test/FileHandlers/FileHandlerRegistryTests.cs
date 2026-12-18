using System.Diagnostics;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.FileHandlers;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Workspace;
using CreatorFlow.PluginSdk;

namespace CreatorFlow.Test.FileHandlers;

public sealed class FileHandlerRegistryTests : IDisposable
{
    private const string PluginId = "sample.cfnote";
    private static readonly string SamplePackage = Path.Combine(AppContext.BaseDirectory, "sample.cfnote");
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "cf-file-handlers-" + Guid.NewGuid().ToString("N"));
    private readonly WorkspaceFiles _files;
    private readonly FileHandlerRegistry _registry = new();

    public FileHandlerRegistryTests()
    {
        Directory.CreateDirectory(_root);
        _files = new WorkspaceFiles(_root);
    }

    [Theory]
    [InlineData(".png", "image", FilePreviewKind.Image, CanvasNodeType.Image, "image/png")]
    [InlineData(".jpg", "image", FilePreviewKind.Image, CanvasNodeType.Image, "image/jpeg")]
    [InlineData(".jpeg", "image", FilePreviewKind.Image, CanvasNodeType.Image, "image/jpeg")]
    [InlineData(".webp", "image", FilePreviewKind.Image, CanvasNodeType.Image, "image/webp")]
    [InlineData(".bmp", "image", FilePreviewKind.Image, CanvasNodeType.Image, "image/bmp")]
    [InlineData(".mp4", "video", FilePreviewKind.Video, CanvasNodeType.Video, "video/mp4")]
    [InlineData(".webm", "video", FilePreviewKind.Video, CanvasNodeType.Video, "video/webm")]
    [InlineData(".mov", "video", FilePreviewKind.Video, CanvasNodeType.Video, "video/quicktime")]
    [InlineData(".mkv", "video", FilePreviewKind.Video, CanvasNodeType.Video, "video/x-matroska")]
    [InlineData(".mp3", "audio", FilePreviewKind.Audio, CanvasNodeType.Audio, "audio/mpeg")]
    [InlineData(".wav", "audio", FilePreviewKind.Audio, CanvasNodeType.Audio, "audio/wav")]
    [InlineData(".ogg", "audio", FilePreviewKind.Audio, CanvasNodeType.Audio, "audio/ogg")]
    [InlineData(".m4a", "audio", FilePreviewKind.Audio, CanvasNodeType.Audio, "audio/mp4")]
    [InlineData(".flac", "audio", FilePreviewKind.Audio, CanvasNodeType.Audio, "audio/flac")]
    [InlineData(".md", "markdown", FilePreviewKind.Markdown, CanvasNodeType.Text, "text/markdown")]
    [InlineData(".markdown", "markdown", FilePreviewKind.Markdown, CanvasNodeType.Text, "text/markdown")]
    [InlineData(".txt", "text", FilePreviewKind.Text, CanvasNodeType.Text, "text/plain")]
    public async Task PreviewAsync_BuiltInExtensionAndUppercase_MapsIdKindNodeAndMime(
        string extension,
        string id,
        FilePreviewKind kind,
        CanvasNodeType nodeType,
        string mimeType)
    {
        var paths = new[]
        {
            $"assets/sample{extension}",
            $"assets/sample{extension.ToUpperInvariant()}",
        };

        foreach (var path in paths)
        {
            await WriteSampleAsync(path, Array.Empty<byte>());

            Assert.Equal(id, _registry.GetHandler(path).Id);
            var preview = await _registry.PreviewAsync(
                _files, path, TestContext.Current.CancellationToken);

            Assert.Equal(path, preview.Path);
            Assert.Equal(kind, preview.Kind);
            Assert.Equal(nodeType, preview.NodeType);
            Assert.Equal(mimeType, preview.MimeType);
            Assert.Null(preview.Error);
        }
    }

    [Theory]
    [InlineData("assets/unknown.gif")]
    [InlineData("assets/unknown.xyz")]
    [InlineData("assets/README")]
    public async Task PreviewAsync_UnknownExtension_UsesLegacyUnsupportedFallback(string path)
    {
        var handler = _registry.GetHandler(path);
        var preview = await _registry.PreviewAsync(
            _files, path, TestContext.Current.CancellationToken);

        Assert.Equal("unsupported", handler.Id);
        Assert.Empty(handler.Extensions);
        Assert.Equal(path, preview.Path);
        Assert.Equal(FilePreviewKind.Unsupported, preview.Kind);
        Assert.Equal(CanvasNodeType.Image, preview.NodeType);
        Assert.Null(preview.MimeType);
        Assert.Null(preview.TextContent);
        Assert.Equal("unsupported_extension", preview.Error);
    }

    [Theory]
    [InlineData(".txt", FilePreviewKind.Text)]
    [InlineData(".md", FilePreviewKind.Markdown)]
    public async Task PreviewAsync_TextAt65536Bytes_ReturnsEntireContent(
        string extension, FilePreviewKind kind)
    {
        var path = "assets/limit" + extension;
        await WriteSampleAsync(path, Enumerable.Repeat((byte)'a', 65_536).ToArray());

        var preview = await _registry.PreviewAsync(
            _files, path, TestContext.Current.CancellationToken);

        Assert.Equal(kind, preview.Kind);
        Assert.Equal(CanvasNodeType.Text, preview.NodeType);
        Assert.Equal(new string('a', 65_536), preview.TextContent);
        Assert.Null(preview.Error);
    }

    [Theory]
    [InlineData(".txt", FilePreviewKind.Text)]
    [InlineData(".md", FilePreviewKind.Markdown)]
    public async Task PreviewAsync_TextAt65537Bytes_ReturnsSanitizedOversizePreview(
        string extension, FilePreviewKind kind)
    {
        var path = "assets/oversize" + extension;
        await WriteSampleAsync(path, Enumerable.Repeat((byte)'a', 65_537).ToArray());

        var preview = await _registry.PreviewAsync(
            _files, path, TestContext.Current.CancellationToken);

        Assert.Equal(path, preview.Path);
        Assert.Equal(kind, preview.Kind);
        Assert.Equal(CanvasNodeType.Text, preview.NodeType);
        Assert.Null(preview.TextContent);
        Assert.Equal("preview_too_large", preview.Error);
    }

    [Theory]
    [InlineData("assets/bom.txt", "Nội dung <script>alert('x')</script>")]
    [InlineData("assets/bom.md", "# Tiêu đề\n<script>alert('x')</script>")]
    [InlineData("assets/bom.markdown", "# Tiêu đề\n<script>alert('x')</script>")]
    public async Task PreviewAsync_Utf8Bom_ReturnsRawTextWithoutBomOrEscaping(
        string path, string content)
    {
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }
            .Concat(System.Text.Encoding.UTF8.GetBytes(content))
            .ToArray();
        await WriteSampleAsync(path, bytes);

        var preview = await _registry.PreviewAsync(
            _files, path, TestContext.Current.CancellationToken);

        Assert.Equal(content, preview.TextContent);
        Assert.Null(preview.Error);
    }

    [Fact]
    public async Task PreviewAsync_RealPngSample_ReturnsImageMetadata()
    {
        const string onePixelPng =
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
        await WriteSampleAsync("assets/pixel.png", Convert.FromBase64String(onePixelPng));

        var preview = await _registry.PreviewAsync(
            _files, "assets/pixel.png", TestContext.Current.CancellationToken);

        Assert.Equal(FilePreviewKind.Image, preview.Kind);
        Assert.Equal(CanvasNodeType.Image, preview.NodeType);
        Assert.Equal("image/png", preview.MimeType);
        Assert.Null(preview.TextContent);
        Assert.Null(preview.Error);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("..\\outside.md")]
    [InlineData("../outside.png")]
    [InlineData("../outside.xyz")]
    public async Task PreviewAsync_PathEscape_UsesWorkspaceGuard(string path)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _registry.PreviewAsync(
            _files, path, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("outside.txt")]
    [InlineData("outside.png")]
    [InlineData("outside.xyz")]
    public async Task PreviewAsync_AbsolutePath_UsesWorkspaceGuard(string fileName)
    {
        var path = Path.Combine(Path.GetTempPath(), fileName);

        await Assert.ThrowsAsync<ArgumentException>(() => _registry.PreviewAsync(
            _files, path, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("secret.txt")]
    [InlineData("secret.png")]
    [InlineData("secret.xyz")]
    public async Task PreviewAsync_ReparsePoint_UsesWorkspaceGuardWithoutReadingTarget(string fileName)
    {
        var outside = Path.Combine(
            Path.GetTempPath(), "cf-file-handlers-outside-" + Guid.NewGuid().ToString("N"));
        var link = Path.Combine(_root, "linked");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(
            Path.Combine(outside, fileName),
            "outside-content-must-not-be-returned",
            TestContext.Current.CancellationToken);

        try
        {
            CreateJunctionOrDirectorySymlinkOrSkip(link, outside);

            await Assert.ThrowsAsync<ArgumentException>(() => _registry.PreviewAsync(
                _files, "linked/" + fileName, TestContext.Current.CancellationToken));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            if (Directory.Exists(outside)) Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task PreviewAsync_PluginLifecycle_ComposesLiveHandlerAndPreservesBuiltIns()
    {
        const string notePath = "assets/note.cfnote";
        const string imagePath = "assets/pixel.png";
        const string content = "Live plugin preview";
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(300));
        var registry = new FileHandlerRegistry(catalog);
        await WriteSampleAsync(notePath, System.Text.Encoding.UTF8.GetBytes(content));
        await WriteSampleAsync("assets/oversize.cfnote", Enumerable.Repeat((byte)'a', 65_537).ToArray());
        await WriteSampleAsync(imagePath, Array.Empty<byte>());

        try
        {
            Assert.Equal("unsupported", registry.GetHandler(notePath).Id);
            var before = await registry.PreviewAsync(
                _files, notePath, TestContext.Current.CancellationToken);
            Assert.Equal(FilePreviewKind.Unsupported, before.Kind);
            Assert.Equal("unsupported_extension", before.Error);
            Assert.Equal("image", registry.GetHandler(imagePath).Id);

            await catalog.LoadAsync(SamplePackage, TestContext.Current.CancellationToken);

            Assert.Equal("cfnote", registry.GetHandler(notePath).Id);
            Assert.Equal("image", registry.GetHandler(imagePath).Id);
            var loaded = await registry.PreviewAsync(
                _files, notePath, TestContext.Current.CancellationToken);
            Assert.Equal(FilePreviewKind.Text, loaded.Kind);
            Assert.Equal(content, loaded.TextContent);
            Assert.Null(loaded.Error);
            var oversize = await registry.PreviewAsync(
                _files, "assets/oversize.cfnote", TestContext.Current.CancellationToken);
            Assert.Null(oversize.TextContent);
            Assert.Equal("preview_too_large", oversize.Error);

            _ = await catalog.UnloadAsync(PluginId, TestContext.Current.CancellationToken);

            Assert.Equal("unsupported", registry.GetHandler(notePath).Id);
            var after = await registry.PreviewAsync(
                _files, notePath, TestContext.Current.CancellationToken);
            Assert.Equal(FilePreviewKind.Unsupported, after.Kind);
            Assert.Equal("unsupported_extension", after.Error);
            Assert.Equal("image", registry.GetHandler(imagePath).Id);
        }
        finally
        {
            _ = await catalog.UnloadAsync(PluginId, TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task PreviewAsync_UnloadDuringPluginRead_CancelsAndReleasesOperation()
    {
        const string path = "assets/blocking.cfnote";
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(300));
        var registry = new FileHandlerRegistry(catalog);
        var files = new BlockingOpenFileReader(_root);
        using var cancellation = new CancellationTokenSource();

        try
        {
            await catalog.LoadAsync(SamplePackage, TestContext.Current.CancellationToken);
            var preview = registry.PreviewAsync(files, path, cancellation.Token);
            await files.OpenStarted.Task.WaitAsync(
                TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

            var unload = catalog.UnloadAsync(PluginId, TestContext.Current.CancellationToken);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                preview.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
            preview = null!;
            _ = await unload.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            unload = null!;
            await AwaitUnloadedAsync(catalog);
            Assert.Equal("unsupported", registry.GetHandler(path).Id);
            var fallback = await registry.PreviewAsync(
                _files, path, TestContext.Current.CancellationToken);
            Assert.Equal(FilePreviewKind.Unsupported, fallback.Kind);
        }
        finally
        {
            cancellation.Cancel();
            _ = await catalog.UnloadAsync(PluginId, TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    private static async Task AwaitUnloadedAsync(PluginCatalog catalog)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var status = await catalog.UnloadAsync(PluginId, timeout.Token);
            if (status == PluginStatus.Unloaded) return;
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class BlockingOpenFileReader(string rootDirectory) : ITextFileReader
    {
        public string RootDirectory { get; } = rootDirectory;

        public TaskCompletionSource OpenStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<Stream> OpenReadAsync(string path, CancellationToken ct = default)
        {
            OpenStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new UnreachableException();
        }
    }

    private async Task WriteSampleAsync(string path, byte[] content)
    {
        var fullPath = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllBytesAsync(fullPath, content, TestContext.Current.CancellationToken);
    }

    private static void CreateJunctionOrDirectorySymlinkOrSkip(string link, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.Start(new ProcessStartInfo(
                "cmd", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            })!;
            process.WaitForExit();
            if (process.ExitCode != 0)
                Assert.Skip($"Junction creation is unavailable (exit {process.ExitCode}).");
        }
        else
        {
            try
            {
                Directory.CreateSymbolicLink(link, target);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                Assert.Skip($"Directory symlink creation is unavailable: {error.Message}");
            }
        }

        if (!Directory.Exists(link)) Assert.Skip("Junction/directory symlink creation is unavailable.");
        Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
