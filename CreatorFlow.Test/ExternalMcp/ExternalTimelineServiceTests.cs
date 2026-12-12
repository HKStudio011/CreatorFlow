using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Media;
using CreatorFlow.Core.Timeline;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using Microsoft.AspNetCore.Http;

namespace CreatorFlow.Test.ExternalMcp;

public sealed class ExternalTimelineServiceTests
{
    private const string ValidToken = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string ProcessSecret = "ffmpeg-secret-that-must-not-escape";
    private const string OnePixelPng =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    [Fact]
    public async Task AddTimelineAsset_PreservesClipOrderAndProbesVideoDuration()
    {
        await using var harness = new Harness();
        harness.CreateProject("Project-A");
        harness.AllowTimeline("Project-A");
        await harness.SeedAssetAsync("Project-A", "assets/a.png");
        await harness.SeedAssetAsync("Project-A", "assets/b.mp4");
        harness.Probe.Duration = 5.25;

        await harness.Tools.AddTimelineAssetAsync(
            "project-a", "assets/a.png", TestContext.Current.CancellationToken);
        await harness.Tools.AddTimelineAssetAsync(
            "project-a", "assets/b.mp4", TestContext.Current.CancellationToken);

        var document = await new TimelineStore(harness.Files("Project-A")).LoadAsync();
        Assert.Equal(2, document.VideoClips.Count);
        Assert.Equal("assets/a.png", document.VideoClips[0].AssetPath);
        Assert.Equal(0, document.VideoClips[0].Order);
        Assert.Equal(0, document.VideoClips[0].Start);
        Assert.Equal(4, document.VideoClips[0].Duration);
        Assert.Equal("assets/b.mp4", document.VideoClips[1].AssetPath);
        Assert.Equal(1, document.VideoClips[1].Order);
        Assert.Equal(4, document.VideoClips[1].Start);
        Assert.Equal(5.25, document.VideoClips[1].Duration);
        Assert.Equal(
            Path.Combine(harness.ProjectDirectory("Project-A"), "assets", "b.mp4"),
            Assert.Single(harness.Probe.ProbedPaths));
    }

    [Fact]
    public async Task SetTimelineAudio_ReplacesExistingAudioWithoutChangingVideoTrack()
    {
        await using var harness = new Harness();
        harness.CreateProject("project-a");
        harness.AllowTimeline();
        await harness.SeedAssetAsync("project-a", "assets/a.png");
        await harness.SeedAssetAsync("project-a", "assets/first.wav");
        await harness.SeedAssetAsync("project-a", "assets/second.wav");
        await harness.Tools.AddTimelineAssetAsync(
            "project-a", "assets/a.png", TestContext.Current.CancellationToken);
        await harness.Tools.SetTimelineAudioAsync(
            "project-a", "assets/first.wav", TestContext.Current.CancellationToken);

        await harness.Tools.SetTimelineAudioAsync(
            "project-a", "assets/second.wav", TestContext.Current.CancellationToken);

        var document = await new TimelineStore(harness.Files("project-a")).LoadAsync();
        Assert.Single(document.VideoClips);
        Assert.Equal("assets/second.wav", document.AudioClip?.AssetPath);
    }

    [Fact]
    public async Task StartTimelineExport_UsesSavedOrderAudioPadTrimAndLinksExportPath()
    {
        await using var harness = new Harness();
        harness.CreateProject("Project-A");
        harness.AllowTimeline("Project-A");
        await harness.SeedAssetAsync("Project-A", "assets/a.png");
        await harness.SeedAssetAsync("Project-A", "assets/b.png");
        await harness.SeedAssetAsync("Project-A", "assets/audio.wav");
        await harness.Tools.AddTimelineAssetAsync(
            "project-a", "assets/a.png", TestContext.Current.CancellationToken);
        await harness.Tools.AddTimelineAssetAsync(
            "project-a", "assets/b.png", TestContext.Current.CancellationToken);
        await harness.Tools.SetTimelineAudioAsync(
            "project-a", "assets/audio.wav", TestContext.Current.CancellationToken);

        var started = await harness.Tools.StartTimelineExportAsync(
            "project-a", TestContext.Current.CancellationToken);
        var taskId = ParseTaskId(started);
        var terminal = await harness.WaitForTerminalAsync("Project-A", taskId);
        var status = DeserializeTask(await harness.Tools.GetTaskStatusAsync(
            "project-a", taskId, TestContext.Current.CancellationToken));

        Assert.Equal(ExternalTaskStatus.Done, terminal.Status);
        Assert.Equal("Project-A", terminal.ProjectName);
        Assert.Equal(ExternalTaskStatus.Done, status.Status);
        Assert.NotNull(terminal.ExportPath);
        Assert.Matches(@"^exports/\d{8}-\d{6}(?:-\d+)?\.mp4$", terminal.ExportPath);
        Assert.Equal(terminal.ExportPath, terminal.Output);
        Assert.True(File.Exists(Path.Combine(
            harness.ProjectDirectory("Project-A"),
            terminal.ExportPath.Replace('/', Path.DirectorySeparatorChar))));
        Assert.Equal(4, harness.Runner.Calls.Count);
        var first = harness.Runner.Calls[0].ArgumentList.ToArray();
        var second = harness.Runner.Calls[1].ArgumentList.ToArray();
        Assert.Contains(Path.Combine("assets", "a.png"), first[Array.IndexOf(first, "-i") + 1]);
        Assert.Contains(Path.Combine("assets", "b.png"), second[Array.IndexOf(second, "-i") + 1]);
        var mux = harness.Runner.Calls[3].ArgumentList.ToArray();
        Assert.Equal("apad", mux[Array.IndexOf(mux, "-af") + 1]);
        Assert.Equal("8", mux[Array.IndexOf(mux, "-t") + 1]);
        Assert.DoesNotContain("-shortest", mux);
        Assert.All(harness.Runner.Calls, call =>
        {
            Assert.False(call.UseShellExecute);
            Assert.Equal("ffmpeg-test", call.FileName);
        });
    }

    [Fact]
    public async Task CancelTimelineExport_FFmpegBlocked_ReleasesLeaseAndPublishesNoPartialMp4()
    {
        await using var harness = new Harness();
        harness.CreateProject("project-a");
        harness.AllowTimeline();
        await harness.SeedAssetAsync("project-a", "assets/a.png");
        await harness.Tools.AddTimelineAssetAsync(
            "project-a", "assets/a.png", TestContext.Current.CancellationToken);
        harness.Runner.Handler = async (startInfo, ct) =>
        {
            var partialPath = startInfo.ArgumentList[^1];
            Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
            await File.WriteAllTextAsync(partialPath, "partial", ct);
            harness.Runner.Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                throw new InvalidOperationException(ProcessSecret);
            }

            return new ProcessResult { ExitCode = 0 };
        };
        var started = await harness.Tools.StartTimelineExportAsync(
            "project-a", TestContext.Current.CancellationToken);
        var taskId = ParseTaskId(started);
        await harness.Runner.Started.Task.WaitAsync(
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        using (var lease = await harness.Automation.AcquireAgentRunLockAsync(TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken))
        {
            Assert.NotNull(lease);
        }

        var canceled = DeserializeTask(await harness.Tools.CancelTaskAsync(
            "project-a", taskId, TestContext.Current.CancellationToken));

        Assert.Equal(ExternalTaskStatus.Canceled, canceled.Status);
        Assert.True(canceled.CancellationRequested);
        Assert.NotNull(canceled.CompletedUtc);
        Assert.Equal("canceled", canceled.FailureReason);
        Assert.Null(canceled.ExportPath);
        Assert.Equal("", canceled.Output);
        Assert.DoesNotContain(ProcessSecret, canceled.Error ?? "", StringComparison.Ordinal);
        var exports = Path.Combine(harness.ProjectDirectory("project-a"), "exports");
        Assert.False(Directory.Exists(exports) && Directory.GetFiles(exports, "*.mp4").Length != 0);
        using var leaseAfterCancel = await harness.Automation.AcquireAgentRunLockAsync(
            TestContext.Current.CancellationToken).WaitAsync(
                TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        var audits = await new ExternalCallAuditStore(harness.Files("project-a")).ListAsync();
        Assert.Contains(audits, audit => audit.Tool == "start_timeline_export" && audit.TaskId == taskId);
        Assert.All(audits, audit =>
        {
            Assert.DoesNotContain(ProcessSecret, audit.ResultPreview ?? "", StringComparison.Ordinal);
            Assert.DoesNotContain(ProcessSecret, audit.Error ?? "", StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task AddTimelineAsset_ProbeBlocked_AllowsLeaseAndCommitsLatestTimeline()
    {
        await using var harness = new Harness();
        harness.CreateProject("project-a");
        harness.AllowTimeline();
        await harness.SeedAssetAsync("project-a", "assets/existing.png");
        await harness.SeedAssetAsync("project-a", "assets/concurrent.png");
        await harness.SeedAssetAsync("project-a", "assets/a.mp4");
        var store = new TimelineStore(harness.Files("project-a"));
        var initial = new TimelineDocument();
        store.AddImage(initial, "assets/existing.png");
        await store.SaveAsync(initial);
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Probe.Handler = async (_, ct) =>
        {
            probeStarted.TrySetResult();
            await releaseProbe.Task.WaitAsync(ct);
            return 5.25;
        };

        var pending = harness.Tools.AddTimelineAssetAsync(
            "project-a", "assets/a.mp4", TestContext.Current.CancellationToken);
        await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        using (var lease = await harness.Automation.AcquireAgentRunLockAsync(TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken))
        {
            var concurrent = await store.LoadAsync();
            store.AddImage(concurrent, "assets/concurrent.png");
            await store.SaveAsync(concurrent);
        }

        releaseProbe.TrySetResult();
        await pending;

        var document = await store.LoadAsync();
        Assert.Equal(3, document.VideoClips.Count);
        Assert.Equal(
            ["assets/existing.png", "assets/concurrent.png", "assets/a.mp4"],
            document.VideoClips.Select(clip => clip.AssetPath));
        Assert.Equal(5.25, document.VideoClips[^1].Duration);
        Assert.Equal(8, document.VideoClips[^1].Start);
    }

    [Fact]
    public async Task AddTimelineAsset_ProbeBlocked_CancellationStopsProbeWithoutSaving()
    {
        await using var harness = new Harness();
        harness.CreateProject("project-a");
        harness.AllowTimeline();
        await harness.SeedAssetAsync("project-a", "assets/existing.png");
        await harness.SeedAssetAsync("project-a", "assets/a.mp4");
        var store = new TimelineStore(harness.Files("project-a"));
        var initial = new TimelineDocument();
        store.AddImage(initial, "assets/existing.png");
        await store.SaveAsync(initial);
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Probe.Handler = async (_, ct) =>
        {
            probeStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                probeCanceled.TrySetResult();
                throw;
            }

            return 5.25;
        };
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var pending = harness.Tools.AddTimelineAssetAsync("project-a", "assets/a.mp4", cancellation.Token);
        await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(
            TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));
        await probeCanceled.Task.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        var document = await store.LoadAsync();
        Assert.Equal("assets/existing.png", Assert.Single(document.VideoClips).AssetPath);
    }

    [Fact]
    public async Task TimelineTools_WithoutTimelineCategory_DenyWithoutMutationTaskOrProcess()
    {
        await using var harness = new Harness();
        harness.CreateProject("project-a");
        harness.AllowTimeline(timeline: false);
        await harness.SeedAssetAsync("project-a", "assets/a.png");
        await harness.SeedAssetAsync("project-a", "assets/audio.wav");

        var addError = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.AddTimelineAssetAsync(
            "project-a", "assets/a.png", TestContext.Current.CancellationToken));
        var audioError = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.SetTimelineAudioAsync(
            "project-a", "assets/audio.wav", TestContext.Current.CancellationToken));
        var exportError = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.StartTimelineExportAsync(
            "project-a", TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status403Forbidden, addError.StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, audioError.StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, exportError.StatusCode);
        Assert.False(File.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "timeline.json")));
        Assert.False(Directory.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "externalTasks")));
        Assert.Empty(harness.Runner.Calls);
    }

    [Fact]
    public async Task CancelTimelineExport_ImmediatelyAfterRunnerReturn_DeletesCompletedMp4()
    {
        var cancellationPersisted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelStarted = new TaskCompletionSource<Task<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        ExternalMcpTools? tools = null;
        string? startedTaskId = null;
        await using var harness = new Harness(
            afterRunner: async _ =>
            {
                var cancelPending = tools!.CancelTaskAsync(
                    "project-a", startedTaskId!, TestContext.Current.CancellationToken);
                cancelStarted.TrySetResult(cancelPending);
                await cancellationPersisted.Task;
            },
            onTaskSaved: task =>
            {
                if (task.CancellationRequested) cancellationPersisted.TrySetResult();
                return Task.CompletedTask;
            });
        tools = harness.Tools;
        harness.CreateProject("project-a");
        harness.AllowTimeline();
        await harness.SeedAssetAsync("project-a", "assets/a.png");
        await harness.Tools.AddTimelineAssetAsync(
            "project-a", "assets/a.png", TestContext.Current.CancellationToken);
        var started = await harness.Tools.StartTimelineExportAsync(
            "project-a", TestContext.Current.CancellationToken);
        startedTaskId = ParseTaskId(started);

        var cancelPending = await cancelStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var canceled = DeserializeTask(await cancelPending.WaitAsync(
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.Equal(ExternalTaskStatus.Canceled, canceled.Status);
        var exports = Path.Combine(harness.ProjectDirectory("project-a"), "exports");
        Assert.False(Directory.Exists(exports) && Directory.GetFiles(exports, "*.mp4").Length != 0);
    }

    [Fact]
    public async Task StartTimelineExport_RealFFmpeg_CreatesProbed1080p24Mp4WithPaddedAudio()
    {
        await using var harness = new Harness(realFFmpeg: true);
        harness.CreateProject("project-a");
        harness.AllowTimeline();
        await harness.SeedAssetBytesAsync("project-a", "assets/a.png", Convert.FromBase64String(OnePixelPng));
        await harness.SeedAssetBytesAsync("project-a", "assets/b.png", Convert.FromBase64String(OnePixelPng));
        await GenerateRealAudioFixtureAsync(harness);
        await harness.Tools.AddTimelineAssetAsync(
            "project-a", "assets/a.png", TestContext.Current.CancellationToken);
        await harness.Tools.AddTimelineAssetAsync(
            "project-a", "assets/b.png", TestContext.Current.CancellationToken);
        var store = new TimelineStore(harness.Files("project-a"));
        var document = await store.LoadAsync();
        store.SetImageDuration(document, document.VideoClips[0].Id, 0.2);
        store.SetImageDuration(document, document.VideoClips[1].Id, 0.3);
        await store.SaveAsync(document);
        await harness.Tools.SetTimelineAudioAsync(
            "project-a", "assets/short.wav", TestContext.Current.CancellationToken);

        var started = await harness.Tools.StartTimelineExportAsync(
            "project-a", TestContext.Current.CancellationToken);
        var terminal = await harness.WaitForTerminalAsync(
            "project-a", ParseTaskId(started), timeoutSeconds: 30);

        Assert.Equal(ExternalTaskStatus.Done, terminal.Status);
        Assert.NotNull(terminal.ExportPath);
        var output = Path.Combine(
            harness.ProjectDirectory("project-a"), terminal.ExportPath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(output));
        using var probe = await ProbeRealOutputAsync(output);
        var streams = probe.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        var video = streams.Single(stream => stream.GetProperty("codec_type").GetString() == "video");
        Assert.Equal("h264", video.GetProperty("codec_name").GetString());
        Assert.Equal(1920, video.GetProperty("width").GetInt32());
        Assert.Equal(1080, video.GetProperty("height").GetInt32());
        Assert.Equal("24/1", video.GetProperty("r_frame_rate").GetString());
        Assert.Contains(streams, stream =>
            stream.GetProperty("codec_type").GetString() == "audio" &&
            stream.GetProperty("codec_name").GetString() == "aac");
        var duration = double.Parse(
            probe.RootElement.GetProperty("format").GetProperty("duration").GetString()!,
            CultureInfo.InvariantCulture);
        Assert.InRange(duration, 0.45, 1.5);
    }

    private static async Task GenerateRealAudioFixtureAsync(Harness harness)
    {
        var output = Path.Combine(harness.ProjectDirectory("project-a"), "assets", "short.wav");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var startInfo = new ProcessStartInfo("ffmpeg") { UseShellExecute = false };
        foreach (var argument in new[]
        {
            "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi",
            "-i", "sine=frequency=440:sample_rate=48000", "-t", "0.10", "-ac", "2", output,
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        ProcessResult result;
        try
        {
            result = await new ProcessRunner().RunAsync(startInfo, TestContext.Current.CancellationToken);
        }
        catch (Exception error) when (error is Win32Exception or FileNotFoundException)
        {
            Assert.Skip("Real FFmpeg is unavailable on this host.");
            return;
        }

        Assert.True(result.ExitCode == 0, $"Real FFmpeg audio fixture failed: {result.StandardError}");
    }

    private static async Task<JsonDocument> ProbeRealOutputAsync(string output)
    {
        var startInfo = new ProcessStartInfo("ffprobe") { UseShellExecute = false };
        foreach (var argument in new[]
        {
            "-v", "error", "-show_entries", "stream=codec_type,codec_name,width,height,r_frame_rate",
            "-show_entries", "format=duration", "-of", "json", output,
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        var result = await new ProcessRunner().RunAsync(startInfo, TestContext.Current.CancellationToken);
        Assert.True(result.ExitCode == 0, $"Real FFprobe failed: {result.StandardError}");
        return JsonDocument.Parse(result.StandardOutput);
    }

    private static string ParseTaskId(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("taskId").GetString()!;
    }

    private static ExternalTask DeserializeTask(string json) =>
        JsonSerializer.Deserialize<ExternalTask>(json, JsonOptions)!;

    private sealed class NotifyingExternalTaskStore(
        WorkspaceFiles files,
        Func<ExternalTask, Task>? onTaskSaved) : IExternalTaskStore
    {
        private readonly ExternalTaskStore _inner = new(files);

        public async Task SaveAsync(ExternalTask task, CancellationToken ct = default)
        {
            await _inner.SaveAsync(task, ct);
            if (onTaskSaved is not null) await onTaskSaved(task);
        }

        public Task<ExternalTask> LoadAsync(string id, CancellationToken ct = default) => _inner.LoadAsync(id, ct);
        public Task<IReadOnlyList<ExternalTask>> ListAsync(CancellationToken ct = default) => _inner.ListAsync(ct);
    }

    private sealed class FakeProbe : IMediaProbe
    {
        public double Duration { get; set; } = 5.25;
        public List<string> ProbedPaths { get; } = [];
        public Func<string, CancellationToken, Task<double>>? Handler { get; set; }

        public Task<double> GetDurationAsync(string absolutePath, CancellationToken cancellationToken = default)
        {
            ProbedPaths.Add(absolutePath);
            return Handler?.Invoke(absolutePath, cancellationToken) ?? Task.FromResult(Duration);
        }
    }

    private sealed record ProcessCall(
        string FileName,
        IReadOnlyList<string> ArgumentList,
        bool UseShellExecute);

    private sealed class FakeRunner : IProcessRunner
    {
        public List<ProcessCall> Calls { get; } = [];
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<ProcessStartInfo, CancellationToken, Task<ProcessResult>>? Handler { get; set; }

        public async Task<ProcessResult> RunAsync(
            ProcessStartInfo startInfo, CancellationToken cancellationToken = default)
        {
            Calls.Add(new ProcessCall(startInfo.FileName, startInfo.ArgumentList.ToArray(), startInfo.UseShellExecute));
            if (Handler is not null) return await Handler(startInfo, cancellationToken);
            var output = startInfo.ArgumentList[^1];
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            await File.WriteAllTextAsync(output, "completed-ffmpeg-output", cancellationToken);
            return new ProcessResult { ExitCode = 0 };
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        public Harness(
            bool realFFmpeg = false,
            Func<ExternalTaskResult, Task>? afterRunner = null,
            Func<ExternalTask, Task>? onTaskSaved = null)
        {
            Root = Path.Combine(Path.GetTempPath(), "cf-external-timeline-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Projects = new ProjectStore(Path.Combine(Root, "workspaces"));
            Automation = new AutomationManager(Projects, new ExternalMcpUnusedChatClient());
            AppSettings = new AppSettings
            {
                FFmpegPath = realFFmpeg ? "ffmpeg" : "ffmpeg-test",
                FFprobePath = realFFmpeg ? "ffprobe" : "ffprobe-test",
            };
            Probe = new FakeProbe();
            Runner = new FakeRunner();
            Timeline = realFFmpeg
                ? new ExternalTimelineService(AppSettings, Automation)
                : new ExternalTimelineService(AppSettings, Automation, _ => Probe, Runner);
            Tasks = new ExternalTaskManager(
                Projects,
                Automation,
                async (task, payload, context, ct) =>
                {
                    var result = await Timeline.RunAsync(task, payload, context, ct);
                    if (afterRunner is not null) await afterRunner(result);
                    return result;
                },
                () => DateTime.UtcNow,
                files => new NotifyingExternalTaskStore(files, onTaskSaved));
            Settings = new McpServerSettings
            {
                Enabled = true,
                Port = 0,
                Token = ValidToken,
                EnabledTools =
                [
                    "add_timeline_asset", "set_timeline_audio", "start_timeline_export",
                    "get_task_status", "cancel_task",
                ],
            };
            var settingsStore = new McpServerSettingsStore(new AppSettings { McpServer = Settings });
            var httpContext = new DefaultHttpContext();
            httpContext.Items[McpAuthMiddleware.ClientIdHashKey] = new string('a', 64);
            httpContext.Items[McpAuthMiddleware.ClientIpKey] = "127.0.0.1";
            Tools = new ExternalMcpTools(
                settingsStore,
                Projects,
                new HttpContextAccessor { HttpContext = httpContext },
                Automation,
                Tasks,
                timelineService: Timeline);
        }

        public string Root { get; }
        public ProjectStore Projects { get; }
        public AutomationManager Automation { get; }
        public AppSettings AppSettings { get; }
        public FakeProbe Probe { get; }
        public FakeRunner Runner { get; }
        public ExternalTimelineService Timeline { get; }
        public ExternalTaskManager Tasks { get; }
        public McpServerSettings Settings { get; }
        public ExternalMcpTools Tools { get; }
        public string? StartedTaskId { get; set; }

        public string ProjectDirectory(string name) => Path.Combine(Projects.RootDirectory, name);
        public WorkspaceFiles Files(string name) => new(ProjectDirectory(name));
        public void CreateProject(string name) => Directory.CreateDirectory(ProjectDirectory(name));

        public void AllowTimeline(string projectName = "project-a", bool timeline = true) => Settings.Projects =
        [
            new McpProjectPermission
            {
                ProjectName = projectName,
                Read = true,
                Write = true,
                Timeline = timeline,
            },
        ];

        public Task SeedAssetAsync(string projectName, string path) =>
            SeedAssetBytesAsync(projectName, path, [1, 2, 3]);

        public async Task SeedAssetBytesAsync(string projectName, string path, byte[] bytes)
        {
            var absolute = Path.Combine(ProjectDirectory(projectName), path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
            await File.WriteAllBytesAsync(absolute, bytes, TestContext.Current.CancellationToken);
        }

        public async Task<ExternalTask> WaitForTerminalAsync(
            string projectName, string taskId, int timeoutSeconds = 5)
        {
            var ct = TestContext.Current.CancellationToken;
            var timeout = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < timeout)
            {
                var task = await Tasks.GetAsync(projectName, taskId, ct);
                if (task.Status is not (ExternalTaskStatus.Queued or ExternalTaskStatus.Running)) return task;
                await Task.Delay(20, ct);
            }

            var last = await Tasks.GetAsync(projectName, taskId, ct);
            Assert.Fail($"Task {taskId} did not finish; last state={last.Status}; error={last.Error}");
            return last;
        }

        public async ValueTask DisposeAsync()
        {
            await Tasks.DisposeAsync();
            await Automation.DisposeAsync();
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }
}
