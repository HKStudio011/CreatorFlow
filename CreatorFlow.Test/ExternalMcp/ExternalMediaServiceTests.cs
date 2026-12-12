using System.Text.Json;
using System.Text.Json.Serialization;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Media;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using Microsoft.AspNetCore.Http;

namespace CreatorFlow.Test.ExternalMcp;

public sealed class ExternalMediaServiceTests
{
    private const string ValidToken = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string ProviderSecret = "http://provider.invalid/secret?key=raw-secret";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    [Theory]
    [InlineData("text2video")]
    [InlineData("../workflow")]
    [InlineData("{\\\"nodes\\\":[]}")]
    public async Task StartMediaGeneration_InvalidWorkflowId_DeniesBeforeTaskOrProvider(string workflowId)
    {
        await using var harness = new Harness();
        harness.CreateProject("project-a");
        harness.AllowMedia();

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.StartMediaGenerationAsync(
            "project-a", "image", workflowId, "a cat",
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal(0, harness.Provider.SubmitCalls);
        Assert.False(Directory.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "externalTasks")));
    }

    [Fact]
    public async Task StartMediaGeneration_UnsupportedKind_DeniesBeforeTaskOrProvider()
    {
        await using var harness = new Harness();
        harness.CreateProject("project-a");
        harness.AllowMedia();

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.StartMediaGenerationAsync(
            "project-a", "audio", "text2img", "a cat",
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal(0, harness.Provider.SubmitCalls);
        Assert.False(Directory.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "externalTasks")));
    }

    [Fact]
    public async Task StartMediaGeneration_MissingProvider_DeniesBeforeTask()
    {
        await using var harness = new Harness(comfyUiUrl: "");
        harness.CreateProject("project-a");
        harness.AllowMedia();

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.StartMediaGenerationAsync(
            "project-a", "image", "text2img", "a cat",
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal(0, harness.Provider.SubmitCalls);
        Assert.False(Directory.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "externalTasks")));
    }

    [Fact]
    public async Task StartMediaGeneration_ProjectWorkflowOverride_CannotSupplyWorkflowJson()
    {
        await using var harness = new Harness();
        harness.CreateProject("project-a");
        harness.AllowMedia();
        await harness.SeedFileAsync(
            "project-a", "assets/workflows/text2img.json", "{\"caller\":\"raw-workflow\"}");

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.StartMediaGenerationAsync(
            "project-a", "image", "text2img", "a cat",
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal(0, harness.Provider.SubmitCalls);
        Assert.False(Directory.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "externalTasks")));
    }

    [Theory]
    [InlineData("../outside.png")]
    [InlineData("/absolute/outside.png")]
    public async Task StartMediaGeneration_InputAssetEscape_DeniesBeforeTaskOrProvider(string inputPath)
    {
        await using var harness = new Harness();
        harness.CreateProject("project-a");
        harness.AllowMedia();

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.StartMediaGenerationAsync(
            "project-a", "image", "text2img", "a cat", inputPath,
            TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal(0, harness.Provider.SubmitCalls);
        Assert.False(Directory.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "externalTasks")));
    }

    [Fact]
    public async Task StartMediaGeneration_Image_LinksMediaTaskAndRealSavedAsset()
    {
        await using var harness = new Harness();
        harness.CreateProject("Project-A");
        harness.AllowMedia("Project-A");

        var started = await harness.Tools.StartMediaGenerationAsync(
            "project-a", "image", "text2img", "a small cat",
            cancellationToken: TestContext.Current.CancellationToken);
        var taskId = ParseTaskId(started);
        var terminal = await harness.WaitForTerminalAsync("Project-A", taskId);
        var status = DeserializeTask(await harness.Tools.GetTaskStatusAsync(
            "project-a", taskId, TestContext.Current.CancellationToken));

        Assert.True(
            terminal.Status == ExternalTaskStatus.Done,
            $"status={terminal.Status}; submit={harness.Provider.SubmitCalls}; download={harness.Provider.DownloadCalls}; error={harness.RunnerError}");
        Assert.Equal("Project-A", terminal.ProjectName);
        Assert.Equal(ExternalTaskStatus.Done, status.Status);
        Assert.NotNull(terminal.MediaTaskId);
        Assert.Equal("assets/generated.png", Assert.Single(JsonSerializer.Deserialize<string[]>(terminal.Output)!));
        Assert.Equal(MediaTaskType.TextToImage, harness.Provider.SubmittedType);
        Assert.Equal("a small cat", harness.Provider.SubmittedPrompt);
        Assert.Contains("UNETLoader", harness.Provider.WorkflowJson, StringComparison.Ordinal);
        var mediaTask = await new MediaTaskStore(harness.Files("Project-A")).LoadAsync(terminal.MediaTaskId);
        Assert.Equal("text2img", mediaTask.Workflow);
        var output = Assert.Single(mediaTask.OutputPaths);
        Assert.Equal("assets/generated.png", output);
        Assert.Equal(
            new byte[] { 1, 2, 3, 4 },
            await File.ReadAllBytesAsync(
                Path.Combine(harness.ProjectDirectory("Project-A"), "assets", "generated.png"),
                TestContext.Current.CancellationToken));
        Assert.DoesNotContain(ProviderSecret, terminal.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(ProviderSecret, terminal.Error ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartMediaGeneration_VideoWithInput_UsesImageToVideoAndSavedOutput()
    {
        await using var harness = new Harness();
        harness.CreateProject("project-a");
        harness.AllowMedia();
        await harness.SeedFileAsync("project-a", "assets/input.png", "image");

        var started = await harness.Tools.StartMediaGenerationAsync(
            "project-a", "video", "text2img", "make it move", "assets/input.png",
            TestContext.Current.CancellationToken);
        var terminal = await harness.WaitForTerminalAsync("project-a", ParseTaskId(started));

        Assert.Equal(ExternalTaskStatus.Done, terminal.Status);
        Assert.Equal(MediaTaskType.ImageToVideo, harness.Provider.SubmittedType);
        var mediaTask = await new MediaTaskStore(harness.Files("project-a")).LoadAsync(terminal.MediaTaskId!);
        Assert.Equal("assets/generated.mp4", Assert.Single(mediaTask.OutputPaths));
        Assert.True(File.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "assets", "generated.mp4")));
    }

    [Fact]
    public async Task CancelMediaTask_DownloadBlocked_ReleasesLeaseAndPublishesNoOutputOrSecret()
    {
        await using var harness = new Harness();
        harness.CreateProject("project-a");
        harness.AllowMedia();
        harness.Provider.DownloadHandler = async (task, files, ct) =>
        {
            await files.WriteBytesAsync("assets/partial.png", new byte[] { 9, 9 }, exclusive: true, ct);
            harness.Provider.DownloadStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                throw new InvalidOperationException(ProviderSecret);
            }

            return [];
        };
        var started = await harness.Tools.StartMediaGenerationAsync(
            "project-a", "image", "text2img", "wait",
            cancellationToken: TestContext.Current.CancellationToken);
        var taskId = ParseTaskId(started);
        await harness.Provider.DownloadStarted.Task.WaitAsync(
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
        Assert.Null(canceled.MediaTaskId);
        Assert.Null(canceled.ExportPath);
        Assert.Equal("", canceled.Output);
        Assert.DoesNotContain(ProviderSecret, canceled.Error ?? "", StringComparison.Ordinal);
        var mediaTasks = await new MediaTaskStore(harness.Files("project-a")).ListAsync();
        var mediaTask = Assert.Single(mediaTasks);
        Assert.Empty(mediaTask.OutputPaths);
        using var leaseAfterCancel = await harness.Automation.AcquireAgentRunLockAsync(
            TestContext.Current.CancellationToken).WaitAsync(
                TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        var audits = await new ExternalCallAuditStore(harness.Files("project-a")).ListAsync();
        Assert.Contains(audits, audit => audit.Tool == "start_media_generation" && audit.TaskId == taskId);
        Assert.All(audits, audit =>
        {
            Assert.DoesNotContain(ProviderSecret, audit.ArgumentsPreview, StringComparison.Ordinal);
            Assert.DoesNotContain(ProviderSecret, audit.ResultPreview ?? "", StringComparison.Ordinal);
            Assert.DoesNotContain(ProviderSecret, audit.Error ?? "", StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task StartMediaGeneration_WithoutMediaCategory_DeniesBeforeTaskOrProvider()
    {
        await using var harness = new Harness();
        harness.CreateProject("project-a");
        harness.AllowMedia(media: false);

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.StartMediaGenerationAsync(
            "project-a", "image", "text2img", "a cat",
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status403Forbidden, error.StatusCode);
        Assert.Equal("project_not_allowed", error.Reason);
        Assert.Equal(0, harness.Provider.SubmitCalls);
        Assert.False(Directory.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "externalTasks")));
    }

    private static string ParseTaskId(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("taskId").GetString()!;
    }

    private static ExternalTask DeserializeTask(string json) =>
        JsonSerializer.Deserialize<ExternalTask>(json, JsonOptions)!;

    private sealed class FakeMediaProvider : IMediaProvider
    {
        public int SubmitCalls { get; private set; }
        public int DownloadCalls { get; private set; }
        public MediaTaskType SubmittedType { get; private set; }
        public string SubmittedPrompt { get; private set; } = "";
        public string WorkflowJson { get; private set; } = "";
        public TaskCompletionSource DownloadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<MediaTask, IWorkspaceFiles, CancellationToken, Task<IReadOnlyList<string>>>? DownloadHandler { get; set; }

        public async Task<MediaTask> SubmitAsync(
            MediaTaskType type, string prompt, JsonDocument workflow, CancellationToken ct = default)
        {
            SubmitCalls++;
            SubmittedType = type;
            SubmittedPrompt = prompt;
            WorkflowJson = workflow.RootElement.GetRawText();
            var task = new MediaTask
            {
                Type = type,
                Prompt = prompt,
                PromptId = "provider-prompt-id",
                Status = MediaTaskStatus.Done,
            };
            await new MediaTaskStore(Files!).SaveAsync(task);
            return task;
        }

        public async Task<IReadOnlyList<string>> DownloadAsync(MediaTask task, CancellationToken ct = default)
        {
            DownloadCalls++;
            await Files!.MkdirAsync("assets", ct);
            if (DownloadHandler is not null) return await DownloadHandler(task, Files, ct);
            var path = task.Type is MediaTaskType.TextToVideo or MediaTaskType.ImageToVideo
                ? "assets/generated.mp4"
                : "assets/generated.png";
            await Files!.WriteBytesAsync(path, new byte[] { 1, 2, 3, 4 }, exclusive: true, ct);
            task.OutputPaths = [path];
            task.Status = MediaTaskStatus.Done;
            await new MediaTaskStore(Files).SaveAsync(task);
            return task.OutputPaths;
        }

        public IWorkspaceFiles? Files { get; set; }
    }

    private sealed class Harness : IAsyncDisposable
    {
        public Harness(string? comfyUiUrl = "http://127.0.0.1:8188")
        {
            Root = Path.Combine(Path.GetTempPath(), "cf-external-media-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Projects = new ProjectStore(Path.Combine(Root, "workspaces"));
            Automation = new AutomationManager(Projects, new ExternalMcpUnusedChatClient());
            AppSettings = new AppSettings { ComfyUiUrl = comfyUiUrl ?? "" };
            Provider = new FakeMediaProvider();
            Media = new ExternalMediaService(AppSettings, files =>
            {
                Provider.Files = files;
                return Provider;
            });
            Tasks = new ExternalTaskManager(Projects, Automation, async (task, payload, context, ct) =>
            {
                try
                {
                    return await Media.RunAsync(task, payload, context, ct);
                }
                catch (Exception error)
                {
                    RunnerError = error;
                    throw;
                }
            });
            Settings = new McpServerSettings
            {
                Enabled = true,
                Port = 0,
                Token = ValidToken,
                EnabledTools = ["start_media_generation", "get_task_status", "cancel_task"],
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
                mediaService: Media);
        }

        public string Root { get; }
        public ProjectStore Projects { get; }
        public AutomationManager Automation { get; }
        public AppSettings AppSettings { get; }
        public FakeMediaProvider Provider { get; }
        public ExternalMediaService Media { get; }
        public ExternalTaskManager Tasks { get; }
        public McpServerSettings Settings { get; }
        public ExternalMcpTools Tools { get; }
        public Exception? RunnerError { get; private set; }

        public string ProjectDirectory(string name) => Path.Combine(Projects.RootDirectory, name);
        public WorkspaceFiles Files(string name) => new(ProjectDirectory(name));
        public void CreateProject(string name) => Directory.CreateDirectory(ProjectDirectory(name));

        public void AllowMedia(string projectName = "project-a", bool media = true) => Settings.Projects =
        [
            new McpProjectPermission
            {
                ProjectName = projectName,
                Read = true,
                Write = true,
                Media = media,
            },
        ];

        public async Task SeedFileAsync(string projectName, string path, string content)
        {
            var absolute = Path.Combine(ProjectDirectory(projectName), path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
            await File.WriteAllTextAsync(absolute, content, TestContext.Current.CancellationToken);
        }

        public async Task<ExternalTask> WaitForTerminalAsync(string projectName, string taskId)
        {
            var ct = TestContext.Current.CancellationToken;
            var timeout = DateTime.UtcNow.AddSeconds(5);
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
