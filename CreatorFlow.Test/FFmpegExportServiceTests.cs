using System.Diagnostics;
using CreatorFlow.Core.Media;
using CreatorFlow.Core.Timeline;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public sealed class FFmpegExportServiceTests : IDisposable
{
    private const string VideoFilter =
        "scale=1920:1080:force_original_aspect_ratio=decrease," +
        "pad=1920:1080:(ow-iw)/2:(oh-ih)/2:black,fps=24,format=yuv420p";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "cf-ffmpeg-export-" + Guid.NewGuid().ToString("N"));
    private readonly WorkspaceFiles _files;
    private readonly FakeProbe _probe = new();
    private readonly FakeRunner _runner = new();
    private readonly FFmpegExportService _service;

    public FFmpegExportServiceTests()
    {
        Directory.CreateDirectory(_root);
        _files = new WorkspaceFiles(_root);
        _service = new FFmpegExportService(_files, _probe, _runner, "ffmpeg-test");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class ListProgress<T> : IProgress<T>
    {
        public List<T> Values { get; } = [];
        public void Report(T value) => Values.Add(value);
    }

    private sealed record ProcessCall(
        string FileName,
        string[] Arguments,
        bool UseShellExecute,
        bool RedirectStandardOutput,
        bool RedirectStandardError);

    private sealed class FakeRunner : IProcessRunner
    {
        public List<ProcessCall> Calls { get; } = [];
        public List<string> ConcatContents { get; } = [];
        public Func<int, ProcessResult>? ResultFactory { get; set; }
        public Func<CancellationToken, Task>? BeforeRun { get; set; }
        public bool CreatePartialOutputOnFailure { get; set; }

        public async Task<ProcessResult> RunAsync(
            ProcessStartInfo startInfo, CancellationToken cancellationToken = default)
        {
            var arguments = startInfo.ArgumentList.ToArray();
            Calls.Add(new ProcessCall(
                startInfo.FileName,
                arguments,
                startInfo.UseShellExecute,
                startInfo.RedirectStandardOutput,
                startInfo.RedirectStandardError));

            if (BeforeRun is not null)
                await BeforeRun(cancellationToken);

            var result = ResultFactory?.Invoke(Calls.Count) ?? new ProcessResult { ExitCode = 0 };
            var concatIndex = Array.IndexOf(arguments, "-f");
            if (concatIndex >= 0 && arguments[concatIndex + 1] == "concat")
            {
                var inputIndex = Array.IndexOf(arguments, "-i");
                ConcatContents.Add(await File.ReadAllTextAsync(arguments[inputIndex + 1], cancellationToken));
            }

            if (result.ExitCode == 0 || CreatePartialOutputOnFailure)
            {
                var outputPath = arguments[^1];
                Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
                await File.WriteAllTextAsync(outputPath, $"ffmpeg-output-{Calls.Count}", cancellationToken);
            }

            return result;
        }
    }

    private sealed class FakeProbe : IMediaProbe
    {
        public double Duration { get; set; } = 4.25;
        public List<string> ProbedPaths { get; } = [];

        public Task<double> GetDurationAsync(
            string absolutePath, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ProbedPaths.Add(absolutePath);
            return Task.FromResult(Duration);
        }
    }

    private string AddAsset(string relativePath)
    {
        var absolutePath = Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);
        File.WriteAllText(absolutePath, "fake-media");
        return absolutePath;
    }

    private static TimelineClip Clip(
        string assetPath, double duration, int order, string id = "clip") =>
        new() { Id = id, AssetPath = assetPath, Duration = duration, Order = order, Start = 99 };

    private void AssertNoExportedMp4()
    {
        var exports = Path.Combine(_root, "exports");
        if (Directory.Exists(exports))
            Assert.Empty(Directory.GetFiles(exports, "*.mp4"));
    }

    [Fact]
    public async Task ExportAsync_Images_NormalizesConcatenatesInOrderAndCleansWork()
    {
        var imageA = AddAsset("assets/a.png");
        var imageB = AddAsset("assets/b.png");
        var document = new TimelineDocument
        {
            VideoClips =
            [
                Clip("assets/b.png", 3, 1, "B"),
                Clip("assets/a.png", 2, 0, "A"),
            ],
        };
        var progress = new ListProgress<ExportTask>();

        var result = await _service.ExportAsync(document, progress, CancellationToken.None);

        Assert.Equal(3, _runner.Calls.Count);
        var first = _runner.Calls[0];
        var second = _runner.Calls[1];
        Assert.Equal(
            ["-n", "-loop", "1", "-i", imageA, "-t", "2", "-vf", VideoFilter,
                "-an", "-c:v", "libx264", "-preset", "veryfast", "-crf", "18",
                "-pix_fmt", "yuv420p", "-r", "24", first.Arguments[^1]],
            first.Arguments);
        Assert.Equal(
            ["-n", "-loop", "1", "-i", imageB, "-t", "3", "-vf", VideoFilter,
                "-an", "-c:v", "libx264", "-preset", "veryfast", "-crf", "18",
                "-pix_fmt", "yuv420p", "-r", "24", second.Arguments[^1]],
            second.Arguments);

        var concat = _runner.Calls[2];
        Assert.Equal(
            ["-n", "-f", "concat", "-safe", "0", "-i", concat.Arguments[6],
                "-c", "copy", concat.Arguments[^1]],
            concat.Arguments);
        Assert.Equal(
            "file 'segment-0000.mp4'\nfile 'segment-0001.mp4'\n",
            Assert.Single(_runner.ConcatContents).Replace("\r\n", "\n"));
        Assert.All(_runner.Calls, call =>
        {
            Assert.Equal("ffmpeg-test", call.FileName);
            Assert.Equal("-n", call.Arguments[0]);
            Assert.DoesNotContain("-y", call.Arguments);
            Assert.DoesNotContain("-shortest", call.Arguments);
            Assert.False(call.UseShellExecute);
            Assert.True(call.RedirectStandardOutput);
            Assert.True(call.RedirectStandardError);
        });

        Assert.Equal(["A", "B"], document.VideoClips.Select(c => c.Id));
        Assert.Equal([0.0, 2.0], document.VideoClips.Select(c => c.Start));
        Assert.StartsWith("exports/", result.OutputPath);
        Assert.EndsWith(".mp4", result.OutputPath);
        Assert.True(File.Exists(Path.Combine(_root, result.OutputPath.Replace('/', Path.DirectorySeparatorChar))));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_root, "exports", ".work")));

        var done = progress.Values.Last();
        Assert.Equal("done", done.Status);
        Assert.Equal(1, done.Progress);
        Assert.Equal(result.OutputPath, done.OutputPath);
        Assert.Null(done.ErrorMessage);
        Assert.Equal(0, progress.Values[0].Progress);
        Assert.Equal("running", progress.Values[0].Status);
        Assert.Equal("assets/a.png", progress.Values[1].CurrentClip);
        Assert.Equal(0.5, progress.Values[1].Progress);
        Assert.Equal("assets/b.png", progress.Values[2].CurrentClip);
        Assert.Equal(1, progress.Values[2].Progress);
        Assert.All(progress.Values, task => Assert.Equal(done.Id, task.Id));
    }

    [Fact]
    public async Task ExportAsync_VideoWithDifferentCodec_ProbesAgainReencodesAndRecalculatesStarts()
    {
        var video = AddAsset("assets/input.webm");
        AddAsset("assets/image.jpg");
        _probe.Duration = 4.25;
        var document = new TimelineDocument
        {
            VideoClips =
            [
                Clip("assets/image.jpg", 1.5, 1, "image"),
                Clip("assets/input.webm", 99, 0, "video"),
            ],
        };

        await _service.ExportAsync(document, null, CancellationToken.None);

        Assert.Equal(video, Assert.Single(_probe.ProbedPaths));
        var normalize = _runner.Calls[0];
        Assert.Equal(
            ["-n", "-i", video, "-t", "4.25", "-vf", VideoFilter,
                "-an", "-c:v", "libx264", "-preset", "veryfast", "-crf", "18",
                "-pix_fmt", "yuv420p", "-r", "24", normalize.Arguments[^1]],
            normalize.Arguments);
        Assert.DoesNotContain("-loop", normalize.Arguments);
        Assert.DoesNotContain("copy", normalize.Arguments);
        Assert.Equal(4.25, document.VideoClips[0].Duration);
        Assert.Equal(0, document.VideoClips[0].Start);
        Assert.Equal(4.25, document.VideoClips[1].Start);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(8)]
    public async Task ExportAsync_AudioShorterOrLonger_UsesApadAacAndTimelineDuration(int audioDuration)
    {
        AddAsset("assets/a.png");
        AddAsset("assets/b.png");
        var audio = AddAsset($"assets/audio-{audioDuration}s.mp3");
        var document = new TimelineDocument
        {
            VideoClips =
            [
                Clip("assets/a.png", 2, 0, "A"),
                Clip("assets/b.png", 3, 1, "B"),
            ],
            AudioClip = Clip($"assets/audio-{audioDuration}s.mp3", 0, 0, "audio"),
        };

        await _service.ExportAsync(document, null, CancellationToken.None);

        Assert.Equal(4, _runner.Calls.Count);
        var mux = _runner.Calls[3];
        Assert.Equal(
            ["-n", "-i", mux.Arguments[2], "-i", audio,
                "-af", "apad", "-c:v", "copy", "-c:a", "aac",
                "-ar", "48000", "-ac", "2", "-t", "5",
                "-movflags", "+faststart", mux.Arguments[^1]],
            mux.Arguments);
        Assert.DoesNotContain("-shortest", mux.Arguments);
        Assert.Equal("-n", mux.Arguments[0]);
        Assert.Empty(_probe.ProbedPaths);
        AssertNoExportedMp4WorkLeft();
    }

    private void AssertNoExportedMp4WorkLeft()
    {
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "exports"), "*.mp4"));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_root, "exports", ".work")));
    }

    [Fact]
    public async Task ExportAsync_SecondExport_ChoosesNewNameAndNeverOverwrites()
    {
        AddAsset("assets/image.png");
        var document = new TimelineDocument
        {
            VideoClips = [Clip("assets/image.png", 2, 0)],
        };

        var first = await _service.ExportAsync(document, null, CancellationToken.None);
        var firstPath = Path.Combine(_root, first.OutputPath.Replace('/', Path.DirectorySeparatorChar));
        var originalContent = await File.ReadAllTextAsync(firstPath, TestContext.Current.CancellationToken);
        var second = await _service.ExportAsync(document, null, CancellationToken.None);

        Assert.NotEqual(first.OutputPath, second.OutputPath);
        Assert.Equal(originalContent, await File.ReadAllTextAsync(
            firstPath, TestContext.Current.CancellationToken));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(_root, "exports"), "*.mp4").Length);
        Assert.All(_runner.Calls, call => Assert.Equal("-n", call.Arguments[0]));
    }

    [Fact]
    public async Task ExportAsync_MissingAsset_ReportsErrorBeforeRunningFFmpeg()
    {
        var document = new TimelineDocument
        {
            VideoClips = [Clip("assets/missing.png", 2, 0)],
        };
        var progress = new ListProgress<ExportTask>();

        await Assert.ThrowsAsync<FileNotFoundException>(
            () => _service.ExportAsync(document, progress, CancellationToken.None));

        Assert.Empty(_runner.Calls);
        Assert.Equal("error", progress.Values.Last().Status);
        Assert.Contains("missing.png", progress.Values.Last().ErrorMessage);
        Assert.Null(progress.Values.Last().OutputPath);
        AssertNoExportedMp4();
    }

    [Fact]
    public async Task ExportAsync_EmptyTimeline_ReportsErrorWithoutOutput()
    {
        var progress = new ListProgress<ExportTask>();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.ExportAsync(new TimelineDocument(), progress, CancellationToken.None));

        Assert.Empty(_runner.Calls);
        Assert.Equal("error", progress.Values.Last().Status);
        AssertNoExportedMp4();
    }

    [Fact]
    public async Task ExportAsync_FFmpegFailsBetweenClips_ReportsErrorAndCreatesNoSuccessOutput()
    {
        AddAsset("assets/a.png");
        AddAsset("assets/b.png");
        var document = new TimelineDocument
        {
            VideoClips =
            [
                Clip("assets/a.png", 2, 0, "A"),
                Clip("assets/b.png", 3, 1, "B"),
            ],
        };
        _runner.ResultFactory = call => call == 2
            ? new ProcessResult { ExitCode = 23, StandardError = "codec mismatch" }
            : new ProcessResult { ExitCode = 0 };
        _runner.CreatePartialOutputOnFailure = true;
        var progress = new ListProgress<ExportTask>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.ExportAsync(document, progress, CancellationToken.None));

        Assert.Contains("23", error.Message);
        Assert.Contains("codec mismatch", error.Message);
        Assert.Equal(2, _runner.Calls.Count);
        AssertNoExportedMp4();
        var failed = progress.Values.Last();
        Assert.Equal("error", failed.Status);
        Assert.Equal("assets/b.png", failed.CurrentClip);
        Assert.Contains("codec mismatch", failed.ErrorMessage);
        Assert.Null(failed.OutputPath);
        Assert.Equal(["A", "B"], document.VideoClips.Select(c => c.Id));
        Assert.Equal([2.0, 3.0], document.VideoClips.Select(c => c.Duration));

        var workDirectory = Assert.Single(Directory.GetDirectories(Path.Combine(_root, "exports", ".work")));
        Assert.Contains("codec mismatch", await File.ReadAllTextAsync(
            Path.Combine(workDirectory, "export.log"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExportAsync_Cancellation_DoesNotPublishPartialOutputAsSuccess()
    {
        AddAsset("assets/image.png");
        var document = new TimelineDocument
        {
            VideoClips = [Clip("assets/image.png", 2, 0)],
        };
        using var cancellation = new CancellationTokenSource();
        _runner.BeforeRun = ct =>
        {
            cancellation.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        var progress = new ListProgress<ExportTask>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _service.ExportAsync(document, progress, cancellation.Token));

        Assert.Single(_runner.Calls);
        AssertNoExportedMp4();
        Assert.Equal("error", progress.Values.Last().Status);
        Assert.Null(progress.Values.Last().OutputPath);
        Assert.DoesNotContain(progress.Values, task => task.Status == "done");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task ExportAsync_InvalidProbedVideoDuration_RejectsBeforeEncoding(double duration)
    {
        AddAsset("assets/movie.mp4");
        _probe.Duration = duration;
        var document = new TimelineDocument
        {
            VideoClips = [Clip("assets/movie.mp4", 7, 0)],
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.ExportAsync(document, null, CancellationToken.None));

        Assert.Empty(_runner.Calls);
        Assert.Equal(7, document.VideoClips[0].Duration);
        AssertNoExportedMp4();
    }

    [Theory]
    [InlineData("../outside.png")]
    [InlineData("C:/outside.png")]
    public async Task ExportAsync_EscapingAssetPath_IsRejectedBeforeFFmpeg(string assetPath)
    {
        var document = new TimelineDocument
        {
            VideoClips = [Clip(assetPath, 2, 0)],
        };

        await Assert.ThrowsAsync<ArgumentException>(
            () => _service.ExportAsync(document, null, CancellationToken.None));

        Assert.Empty(_runner.Calls);
        AssertNoExportedMp4();
    }

    [Fact]
    public async Task ExportAsync_ReparsePointAsset_IsRejectedBeforeFFmpeg()
    {
        if (!OperatingSystem.IsWindows()) return;
        var outside = Path.Combine(Path.GetTempPath(), "cf-export-outside-" + Guid.NewGuid().ToString("N"));
        var assets = Directory.CreateDirectory(Path.Combine(_root, "assets"));
        var link = Path.Combine(assets.FullName, "linked");
        try
        {
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "photo.png"), "outside");
            using var process = Process.Start(new ProcessStartInfo("cmd", $"/c mklink /J \"{link}\" \"{outside}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            })!;
            process.WaitForExit();
            if (!Directory.Exists(link)) return;

            var document = new TimelineDocument
            {
                VideoClips = [Clip("assets/linked/photo.png", 2, 0)],
            };
            await Assert.ThrowsAsync<ArgumentException>(
                () => _service.ExportAsync(document, null, CancellationToken.None));
            Assert.Empty(_runner.Calls);
            AssertNoExportedMp4();
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            if (Directory.Exists(outside)) Directory.Delete(outside, recursive: true);
        }
    }
}
