using CreatorFlow.Core.Media;
using CreatorFlow.Core.Timeline;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class TimelineEditorTests
{
    private sealed class FakeProbe : IMediaProbe
    {
        public double Duration { get; init; } = 5.25;

        public Exception? Error { get; init; }

        public List<string> ProbedPaths { get; } = [];

        public Task<double> GetDurationAsync(
            string absolutePath, CancellationToken cancellationToken = default)
        {
            ProbedPaths.Add(absolutePath);
            if (Error is not null)
                throw Error;
            return Task.FromResult(Duration);
        }
    }

    private static (TimelineEditor Editor, TimelineStore Store, FakeProbe Probe, string Root) Create(
        FakeProbe? probe = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-timeline-editor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var store = new TimelineStore(new WorkspaceFiles(root));
        probe ??= new FakeProbe();
        return (new TimelineEditor(store, probe), store, probe, root);
    }

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AddAssetAsync_Image_AddsFourSecondsWithoutProbing()
    {
        var (editor, _, probe, root) = Create();
        try
        {
            var document = new TimelineDocument();

            var clip = await editor.AddAssetAsync(document, "assets/photo.png");

            Assert.Equal(4, clip.Duration);
            Assert.Same(clip, Assert.Single(document.VideoClips));
            Assert.Equal("assets/photo.png", clip.AssetPath);
            Assert.Empty(probe.ProbedPaths);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task AddAssetAsync_Video_ProbesAbsolutePathAndUsesReturnedDuration()
    {
        var (editor, _, probe, root) = Create(new FakeProbe { Duration = 5.25 });
        try
        {
            var document = new TimelineDocument();

            var clip = await editor.AddAssetAsync(document, "assets/movie.mp4");

            Assert.Equal(5.25, clip.Duration);
            Assert.Same(clip, Assert.Single(document.VideoClips));
            Assert.Equal(Path.Combine(root, "assets", "movie.mp4"), Assert.Single(probe.ProbedPaths));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task AddAssetAsync_Audio_ReplacesExistingBackgroundClipWithoutProbing()
    {
        var (editor, store, probe, root) = Create();
        try
        {
            var document = new TimelineDocument();
            var previous = store.SetAudio(document, "assets/previous.mp3");

            var clip = await editor.AddAssetAsync(document, "assets/music.wav");

            Assert.NotEqual(previous.Id, clip.Id);
            Assert.Same(clip, document.AudioClip);
            Assert.Equal("assets/music.wav", document.AudioClip?.AssetPath);
            Assert.Empty(probe.ProbedPaths);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task AddAssetAsync_UnknownExtension_ThrowsWithoutProbingOrChangingDocument()
    {
        var (editor, store, probe, root) = Create();
        try
        {
            var document = new TimelineDocument();
            var image = store.AddImage(document, "assets/existing.png");
            var audio = store.SetAudio(document, "assets/existing.mp3");

            await Assert.ThrowsAsync<ArgumentException>(
                () => editor.AddAssetAsync(document, "assets/notes.txt"));

            Assert.Same(image, Assert.Single(document.VideoClips));
            Assert.Same(audio, document.AudioClip);
            Assert.Empty(probe.ProbedPaths);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task AddAssetAsync_ProbeFailure_ThrowsWithoutChangingDocument()
    {
        var probeError = new InvalidOperationException("FFprobe could not read the video.");
        var (editor, store, probe, root) = Create(new FakeProbe { Error = probeError });
        try
        {
            var document = new TimelineDocument();
            var image = store.AddImage(document, "assets/existing.png");
            var audio = store.SetAudio(document, "assets/existing.mp3");

            var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
                () => editor.AddAssetAsync(document, "assets/movie.mp4"));

            Assert.Same(probeError, thrown);
            Assert.Same(image, Assert.Single(document.VideoClips));
            Assert.Same(audio, document.AudioClip);
            Assert.Single(probe.ProbedPaths);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task AddAssetAsync_FileSymlinkVideo_ThrowsBeforeProbeAndKeepsDocument()
    {
        var (editor, _, probe, root) = Create();
        var outside = Path.Combine(Path.GetTempPath(), "cf-editor-outside-" + Guid.NewGuid().ToString("N"));
        var assets = Directory.CreateDirectory(Path.Combine(root, "assets"));
        var link = Path.Combine(assets.FullName, "linked.mp4");
        try
        {
            Directory.CreateDirectory(outside);
            var target = Path.Combine(outside, "outside.mp4");
            File.WriteAllText(target, "outside");
            CreateFileSymlinkOrSkip(link, target);

            var document = new TimelineDocument();
            await Assert.ThrowsAsync<ArgumentException>(
                () => editor.AddAssetAsync(document, "assets/linked.mp4"));

            Assert.Empty(probe.ProbedPaths);
            Assert.Empty(document.VideoClips);
            Assert.Null(document.AudioClip);
        }
        finally
        {
            if (File.Exists(link)) File.Delete(link);
            Cleanup(root);
            if (Directory.Exists(outside)) Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task AddAssetAsync_JunctionDirectoryVideo_ThrowsBeforeProbeAndKeepsDocument()
    {
        var (editor, _, probe, root) = Create();
        var outside = Path.Combine(Path.GetTempPath(), "cf-editor-outside-" + Guid.NewGuid().ToString("N"));
        var assets = Directory.CreateDirectory(Path.Combine(root, "assets"));
        var link = Path.Combine(assets.FullName, "linked");
        try
        {
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "outside.mp4"), "outside");
            CreateJunctionOrDirectorySymlinkOrSkip(link, outside);

            var document = new TimelineDocument();
            await Assert.ThrowsAsync<ArgumentException>(
                () => editor.AddAssetAsync(document, "assets/linked/outside.mp4"));

            Assert.Empty(probe.ProbedPaths);
            Assert.Empty(document.VideoClips);
            Assert.Null(document.AudioClip);
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            Cleanup(root);
            if (Directory.Exists(outside)) Directory.Delete(outside, recursive: true);
        }
    }

    private static void CreateFileSymlinkOrSkip(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            Assert.Skip($"File symlink creation is unavailable: {ex.Message}");
        }

        Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
    }

    private static void CreateJunctionOrDirectorySymlinkOrSkip(string link, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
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
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                Assert.Skip($"Directory symlink creation is unavailable: {ex.Message}");
            }
        }

        if (!Directory.Exists(link))
            Assert.Skip("Junction/directory symlink creation is unavailable.");
        Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
    }
}
