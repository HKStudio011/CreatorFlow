using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Media;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using Microsoft.AspNetCore.Http;

namespace CreatorFlow.Test.ExternalMcp;

[Collection("Mcp process lifecycle")]
public sealed class ExternalMediaServiceTests
{
    private const string ValidToken = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string ProviderSecret = "http://provider.invalid/secret?key=raw-secret";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    [Theory]
    [InlineData("unknown-workflow")]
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
            "project-a", "image", "img2img", "a cat", inputPath,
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

    [Theory]
    [InlineData("image", "img2img", MediaTaskType.ImageToImage, true, "VAEEncode", "assets/generated.png")]
    [InlineData("video", "text2video", MediaTaskType.TextToVideo, false, "EmptyHunyuanLatentVideo", "assets/generated.mp4")]
    [InlineData("video", "img2video", MediaTaskType.ImageToVideo, true, "WanImageToVideo", "assets/generated.mp4")]
    public async Task StartMediaGeneration_BuiltInModes_UploadInputAndInjectMatchingGraph(
        string kind,
        string workflowId,
        MediaTaskType expectedType,
        bool withInput,
        string requiredNode,
        string expectedOutput)
    {
        await using var harness = new Harness();
        harness.CreateProject("project-a");
        harness.AllowMedia();
        if (withInput) await harness.SeedFileAsync("project-a", "assets/input.png", "image");

        var started = await harness.Tools.StartMediaGenerationAsync(
            "project-a", kind, workflowId, "make it move", withInput ? "assets/input.png" : null,
            TestContext.Current.CancellationToken);
        var terminal = await harness.WaitForTerminalAsync("project-a", ParseTaskId(started));

        Assert.Equal(ExternalTaskStatus.Done, terminal.Status);
        Assert.Equal(expectedType, harness.Provider.SubmittedType);
        Assert.Contains(requiredNode, harness.Provider.WorkflowJson, StringComparison.Ordinal);
        Assert.Equal(withInput ? 1 : 0, harness.Provider.UploadCalls);
        if (withInput)
        {
            Assert.Equal(["upload:input.png", "submit"], harness.Provider.Events);
            using var workflow = JsonDocument.Parse(harness.Provider.WorkflowJson);
            var loadImage = workflow.RootElement.EnumerateObject().Single(node =>
                node.Value.GetProperty("class_type").GetString() == "LoadImage");
            Assert.Equal("input.png", loadImage.Value.GetProperty("inputs").GetProperty("image").GetString());
        }
        var mediaTask = await new MediaTaskStore(harness.Files("project-a")).LoadAsync(terminal.MediaTaskId!);
        Assert.Equal(expectedOutput, Assert.Single(mediaTask.OutputPaths));
        Assert.True(File.Exists(Path.Combine(
            harness.ProjectDirectory("project-a"), expectedOutput.Replace('/', Path.DirectorySeparatorChar))));
    }

    [Theory]
    [InlineData("image", "text2video", false)]
    [InlineData("image", "img2img", false)]
    [InlineData("image", "text2img", true)]
    [InlineData("video", "text2img", false)]
    [InlineData("video", "text2video", true)]
    public async Task StartMediaGeneration_WorkflowModeMismatch_DeniesBeforeTaskOrProvider(
        string kind, string workflowId, bool withInput)
    {
        await using var harness = new Harness();
        harness.CreateProject("project-a");
        harness.AllowMedia();
        if (withInput) await harness.SeedFileAsync("project-a", "assets/input.png", "image");

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.StartMediaGenerationAsync(
            "project-a", kind, workflowId, "a cat", withInput ? "assets/input.png" : null,
            TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal(0, harness.Provider.SubmitCalls);
        Assert.Equal(0, harness.Provider.UploadCalls);
        Assert.False(Directory.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "externalTasks")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Provider_Cancel_MissingPromptId_ReturnsAlreadyCompletedWithoutHttp(string? promptId)
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-media-cancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var requestCount = 0;
            var files = new WorkspaceFiles(root);
            var client = new ComfyUiClient(new HttpClient(new AsyncFakeHandler((_, _) =>
            {
                requestCount++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            })), "http://127.0.0.1:8188");
            var provider = new ComfyUiMediaProvider(client, new MediaTaskStore(files), files);

            var result = await provider.CancelAsync(
                new MediaTask { PromptId = promptId }, TestContext.Current.CancellationToken);

            Assert.Equal(ComfyUiCancellationResult.AlreadyCompleted, result);
            Assert.Equal(0, requestCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelMediaTask_DownloadBlocked_RemoteFailureOrTimeoutStillCompensates(
        bool remoteTimesOut)
    {
        await using var harness = new Harness();
        harness.CreateProject("project-a");
        harness.AllowMedia();
        harness.Provider.DownloadHandler = async (task, files, ct) =>
        {
            await files.MkdirAsync("assets/.staging", ct);
            await files.MkdirAsync($"assets/.staging/{task.Id}", ct);
            await files.WriteBytesAsync("assets/partial.png", new byte[] { 9, 9 }, exclusive: true, ct);
            await files.WriteBytesAsync(
                $"assets/.staging/{task.Id}/partial.png", new byte[] { 8, 8 }, exclusive: true, ct);
            task.OutputPaths = ["assets/partial.png"];
            await new MediaTaskStore(files).SaveAsync(task);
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
        harness.Provider.CancelHandler = async (task, ct) =>
        {
            harness.Provider.CancelSawOutputs = File.Exists(Path.Combine(
                harness.ProjectDirectory("project-a"), "assets", "partial.png")) &&
                Directory.Exists(Path.Combine(
                    harness.ProjectDirectory("project-a"), "assets", ".staging", task.Id));
            using (await harness.Automation.AcquireAgentRunLockAsync(TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken))
            {
                harness.Provider.CancelAcquiredLease = true;
            }

            if (!remoteTimesOut) throw new InvalidOperationException(ProviderSecret);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                harness.Provider.CancelTokenCanceled = true;
                throw;
            }

            return ComfyUiCancellationResult.Confirmed;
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
            "project-a", taskId, TestContext.Current.CancellationToken).WaitAsync(
                TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken));

        Assert.Equal(1, harness.Provider.CancelCalls);
        Assert.True(harness.Provider.CancelSawOutputs);
        Assert.True(harness.Provider.CancelAcquiredLease);
        Assert.False(harness.Provider.CancelTokenStartedCanceled);
        Assert.Equal(remoteTimesOut, harness.Provider.CancelTokenCanceled);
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
        Assert.Equal("failed", mediaTask.Params["remoteCancellation"]);
        Assert.DoesNotContain(ProviderSecret, mediaTask.ErrorMessage ?? "", StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(
            harness.ProjectDirectory("project-a"), "assets", "partial.png")));
        Assert.False(Directory.Exists(Path.Combine(
            harness.ProjectDirectory("project-a"), "assets", ".staging", mediaTask.Id)));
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
    public async Task CancelMediaTask_RealProviderDuringPoll_AwaitsListenerAndBlocksLateDone()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var server = ControlledWebSocketServer.Start();
        MediaTaskStore? store = null;
        AutomationManager? automation = null;
        var remoteLeaseAcquired = false;
        var queueReads = 0;
        var requests = new List<string>();
        var promptSubmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new ComfyUiClient(new HttpClient(new AsyncFakeHandler(async (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Add($"{request.Method} {path}");
            if (path == "/prompt") promptSubmitted.TrySetResult();
            if (path is "/queue" or "/interrupt")
            {
                using var lease = await automation!.AcquireAgentRunLockAsync(TestContext.Current.CancellationToken)
                    .WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                remoteLeaseAcquired = true;
            }

            return path switch
            {
                "/prompt" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"prompt_id\":\"abc-123\"}", Encoding.UTF8, "application/json"),
                },
                "/queue" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(queueReads++ == 0
                        ? "{\"queue_running\":[[0,\"abc-123\",{}, {\"client_id\":\"client\"},[]]],\"queue_pending\":[]}"
                        : "{\"queue_running\":[],\"queue_pending\":[]}", Encoding.UTF8, "application/json"),
                },
                "/interrupt" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                },
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        })), server.BaseUrl);
        await using var harness = new Harness(providerFactory: (files, leaseFactory) =>
        {
            store = new MediaTaskStore(files);
            return new ComfyUiMediaProvider(client, store, files, leaseFactory);
        });
        automation = harness.Automation;
        harness.CreateProject("project-a");
        harness.AllowMedia();
        var started = await harness.Tools.StartMediaGenerationAsync(
            "project-a", "image", "text2img", "wait",
            cancellationToken: TestContext.Current.CancellationToken);
        var taskId = ParseTaskId(started);
        await promptSubmitted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await server.Connected.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var canceled = DeserializeTask(await harness.Tools.CancelTaskAsync(
            "project-a", taskId, TestContext.Current.CancellationToken));
        await server.SendExecutionSuccessAsync("abc-123");
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Equal(ExternalTaskStatus.Canceled, canceled.Status);
        Assert.True(remoteLeaseAcquired);
        Assert.Equal(
            ["GET /queue", "POST /interrupt", "GET /queue"],
            requests.TakeLast(3).ToArray());
        var mediaTask = Assert.Single(await store!.ListAsync());
        Assert.NotEqual(MediaTaskStatus.Done, mediaTask.Status);
        Assert.Empty(mediaTask.OutputPaths);
        Assert.Equal("confirmed", mediaTask.Params["remoteCancellation"]);
    }

    [Fact]
    public async Task CancelMediaTask_ProviderDoneSaveRace_CompensatesMediaAndAssets()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var server = ControlledWebSocketServer.Start();
        var doneSaveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDoneSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var promptSubmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        MediaTaskStore? store = null;
        var client = new ComfyUiClient(new HttpClient(new AsyncFakeHandler((request, _) =>
            Task.FromResult(request.RequestUri!.AbsolutePath switch
            {
                "/prompt" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"prompt_id\":\"abc-123\"}", Encoding.UTF8, "application/json"),
                },
                "/history/abc-123" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"abc-123\":{\"outputs\":{\"9\":{\"images\":[{\"filename\":\"image.png\",\"subfolder\":\"\",\"type\":\"output\"}]}}}}",
                        Encoding.UTF8, "application/json"),
                },
                "/view" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) },
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            }))), server.BaseUrl);
        await using var harness = new Harness(providerFactory: (files, leaseFactory) =>
        {
            var tracking = new TrackingWorkspaceFiles(files, () => false);
            tracking.BeforeWriteJson = async (_, data) =>
            {
                if (data is MediaTask { PromptId: "abc-123" }) promptSubmitted.TrySetResult();
                if (data is MediaTask { Status: MediaTaskStatus.Done, OutputPaths.Count: > 0 })
                {
                    doneSaveStarted.TrySetResult();
                    await releaseDoneSave.Task;
                }
            };
            store = new MediaTaskStore(tracking);
            return new ComfyUiMediaProvider(client, store, tracking, leaseFactory);
        });
        harness.CreateProject("project-a");
        harness.AllowMedia();
        var started = await harness.Tools.StartMediaGenerationAsync(
            "project-a", "image", "text2img", "race",
            cancellationToken: TestContext.Current.CancellationToken);
        var taskId = ParseTaskId(started);
        await server.Connected.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await promptSubmitted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await server.SendExecutionSuccessAsync("abc-123");
        await doneSaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var cancelPending = harness.Tools.CancelTaskAsync(
            "project-a", taskId, TestContext.Current.CancellationToken);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        releaseDoneSave.TrySetResult();
        var canceled = DeserializeTask(await cancelPending.WaitAsync(
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.Equal(ExternalTaskStatus.Canceled, canceled.Status);
        var mediaTask = Assert.Single(await store!.ListAsync());
        Assert.NotEqual(MediaTaskStatus.Done, mediaTask.Status);
        Assert.Empty(mediaTask.OutputPaths);
        Assert.False(File.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "assets", "image.png")));
    }

    [Fact]
    public async Task CancelMediaTask_ImmediatelyAfterRunnerReturn_CompensatesDoneMediaAndAssets()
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
        harness.Provider.CancelHandler = async (_, _) =>
        {
            harness.Provider.CancelSawOutputs = File.Exists(Path.Combine(
                harness.ProjectDirectory("project-a"), "assets", "generated.png"));
            using var lease = await harness.Automation.AcquireAgentRunLockAsync(TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            harness.Provider.CancelAcquiredLease = true;
            return ComfyUiCancellationResult.AlreadyCompleted;
        };
        harness.CreateProject("project-a");
        harness.AllowMedia();
        var started = await harness.Tools.StartMediaGenerationAsync(
            "project-a", "image", "text2img", "return-race",
            cancellationToken: TestContext.Current.CancellationToken);
        startedTaskId = ParseTaskId(started);

        var cancelPending = await cancelStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var canceled = DeserializeTask(await cancelPending.WaitAsync(
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.Equal(ExternalTaskStatus.Canceled, canceled.Status);
        Assert.NotNull(canceled.CompletedUtc);
        Assert.Equal("", canceled.Output);
        Assert.Null(canceled.MediaTaskId);
        Assert.Equal(1, harness.Provider.CancelCalls);
        Assert.True(harness.Provider.CancelSawOutputs);
        Assert.True(harness.Provider.CancelAcquiredLease);
        var mediaTask = Assert.Single(await new MediaTaskStore(harness.Files("project-a")).ListAsync());
        Assert.NotEqual(MediaTaskStatus.Done, mediaTask.Status);
        Assert.Empty(mediaTask.OutputPaths);
        Assert.Equal("already_completed", mediaTask.Params["remoteCancellation"]);
        Assert.False(File.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "assets", "generated.png")));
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

    private sealed class FakeMediaProvider : IMediaProvider, IMediaInputProvider, IMediaProviderCancellation
    {
        public int SubmitCalls { get; private set; }
        public int DownloadCalls { get; private set; }
        public int UploadCalls { get; private set; }
        public int CancelCalls { get; private set; }
        public bool CancelSawOutputs { get; set; }
        public bool CancelAcquiredLease { get; set; }
        public bool CancelTokenStartedCanceled { get; private set; }
        public bool CancelTokenCanceled { get; set; }
        public List<string> Events { get; } = [];
        public MediaTaskType SubmittedType { get; private set; }
        public string SubmittedPrompt { get; private set; } = "";
        public string WorkflowJson { get; private set; } = "";
        public TaskCompletionSource DownloadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<MediaTask, IWorkspaceFiles, CancellationToken, Task<IReadOnlyList<string>>>? DownloadHandler { get; set; }
        public Func<MediaTask, CancellationToken, Task<ComfyUiCancellationResult>>? CancelHandler { get; set; }

        public Task<ComfyUiCancellationResult> CancelAsync(MediaTask task, CancellationToken ct = default)
        {
            CancelCalls++;
            Events.Add("cancel");
            CancelTokenStartedCanceled = ct.IsCancellationRequested;
            return CancelHandler?.Invoke(task, ct) ?? Task.FromResult(ComfyUiCancellationResult.Confirmed);
        }

        public Task<string> UploadInputAsync(string absolutePath, CancellationToken ct = default)
        {
            UploadCalls++;
            Events.Add("upload:" + Path.GetFileName(absolutePath));
            return Task.FromResult(Path.GetFileName(absolutePath));
        }

        public async Task<MediaTask> SubmitAsync(
            MediaTaskType type, string prompt, JsonDocument workflow, CancellationToken ct = default)
        {
            SubmitCalls++;
            Events.Add("submit");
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
        public Harness(
            string? comfyUiUrl = "http://127.0.0.1:8188",
            ExternalMediaProviderFactory? providerFactory = null,
            Func<ExternalTaskResult, Task>? afterRunner = null,
            Func<ExternalTask, Task>? onTaskSaved = null)
        {
            Root = Path.Combine(Path.GetTempPath(), "cf-external-media-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Projects = new ProjectStore(Path.Combine(Root, "workspaces"));
            Automation = new AutomationManager(Projects, new ExternalMcpUnusedChatClient());
            AppSettings = new AppSettings { ComfyUiUrl = comfyUiUrl ?? "" };
            Provider = new FakeMediaProvider();
            providerFactory ??= (files, _) =>
            {
                Provider.Files = files;
                return Provider;
            };
            Media = new ExternalMediaService(AppSettings, providerFactory);
            Tasks = new ExternalTaskManager(
                Projects,
                Automation,
                async (task, payload, context, ct) =>
                {
                    try
                    {
                        var result = await Media.RunAsync(task, payload, context, ct);
                        if (afterRunner is not null) await afterRunner(result);
                        return result;
                    }
                    catch (Exception error)
                    {
                        RunnerError = error;
                        throw;
                    }
                },
                () => DateTime.UtcNow,
                files => new NotifyingExternalTaskStore(files, onTaskSaved));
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
        public string? StartedTaskId { get; set; }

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
