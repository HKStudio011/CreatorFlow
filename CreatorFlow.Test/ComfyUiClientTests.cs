using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Media;
using CreatorFlow.Core.Workspace;
using CreatorFlow.Test.ExternalMcp;

namespace CreatorFlow.Test;

[Collection("Mcp process lifecycle")]
public class ComfyUiClientTests
{
    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }

    private static ComfyUiClient ClientReturning(HttpStatusCode status, string body)
        => new(new HttpClient(new FakeHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        })), "http://127.0.0.1:8188");

    private static ComfyUiClient ClientWithHistoryAndFile(string historyBody, byte[] fileBytes)
        => new(new HttpClient(new FakeHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/history/abc-123" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(historyBody, Encoding.UTF8, "application/json"),
            },
            "/view" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(fileBytes),
            },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        })), "http://127.0.0.1:8188");

    [Fact]
    public async Task SubmitPrompt_ReturnsPromptId()
    {
        var client = ClientReturning(HttpStatusCode.OK, "{\"prompt_id\": \"abc-123\"}");

        var id = await client.SubmitPromptAsync(JsonDocument.Parse("{}"), "client-1");

        Assert.Equal("abc-123", id);
    }

    [Fact]
    public async Task SubmitPrompt_NodeErrors_ThrowsWithDetails()
    {
        var client = ClientReturning(HttpStatusCode.BadRequest, "{\"node_errors\": {\"3\": \"invalid model\"}}");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.SubmitPromptAsync(JsonDocument.Parse("{}"), "client-1"));

        Assert.Contains("invalid model", ex.Message);
    }

    [Fact]
    public async Task GetOutputPaths_ReturnsPaths()
    {
        var body = "{\"abc-123\": {\"outputs\": {\"9\": {\"images\": [{\"filename\": \"image_0001.png\", \"subfolder\": \"\", \"type\": \"output\"}]}}}}";
        var client = ClientReturning(HttpStatusCode.OK, body);

        var paths = await client.GetOutputPathsAsync("abc-123");

        var path = Assert.Single(paths);
        Assert.Equal("/image_0001.png (output)", path);
    }

    [Fact]
    public async Task GetOutputPaths_ReturnsAnimatedVideoPaths()
    {
        var body = "{\"abc-123\": {\"outputs\": {\"12\": {\"gifs\": [{\"filename\": \"clip_0001.webp\", \"subfolder\": \"video\", \"type\": \"output\", \"format\": \"image/webp\"}]}}}}";
        var client = ClientReturning(HttpStatusCode.OK, body);

        var paths = await client.GetOutputPathsAsync("abc-123");

        var path = Assert.Single(paths);
        Assert.Equal("video/clip_0001.webp (output)", path);
    }

    [Fact]
    public async Task Download_ReturnsBytes()
    {
        var client = ClientReturning(HttpStatusCode.OK, "binary-data");

        var bytes = await client.DownloadAsync("/image_0001.png (output)");

        Assert.Equal("binary-data", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public async Task Download_RootOutput_UsesEmptySubfolder()
    {
        string? requestedUrl = null;
        var client = new ComfyUiClient(new HttpClient(new FakeHandler(request =>
        {
            requestedUrl = request.RequestUri!.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3]),
            };
        })), "http://127.0.0.1:8188");

        await client.DownloadAsync("/image_0001.png (output)");

        Assert.NotNull(requestedUrl);
        Assert.Contains("filename=image_0001.png", requestedUrl);
        Assert.Contains("subfolder=&", requestedUrl);
        Assert.Contains("type=output", requestedUrl);
    }

    [Fact]
    public async Task CancelPrompt_Pending_DeletesOnlyTargetAndConfirmsAfterQueueRead()
    {
        var requests = new List<string>();
        string? deleteBody = null;
        var queueReads = 0;
        var client = new ComfyUiClient(new HttpClient(new FakeHandler(request =>
        {
            requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/queue")
            {
                queueReads++;
                return JsonResponse(queueReads == 1
                    ? "{\"queue_running\":[],\"queue_pending\":[[0,\"prompt-a\",{\"workflow\":\"secret-a\"},{\"client_id\":\"client\"},[]],[1,\"prompt-b\",{}, {\"client_id\":\"client\"},[]]]}"
                    : "{\"queue_running\":[],\"queue_pending\":[[1,\"prompt-b\",{}, {\"client_id\":\"client\"},[]]]}");
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/queue")
            {
                deleteBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return JsonResponse("{}");
            }

            throw new InvalidOperationException("Unexpected HTTP request.");
        })), "http://127.0.0.1:8188");

        var result = await client.CancelPromptAsync("prompt-a", TestContext.Current.CancellationToken);

        Assert.Equal(ComfyUiCancellationResult.Confirmed, result);
        Assert.Equal(new[] { "GET /queue", "POST /queue", "GET /queue" }, requests);
        using var body = JsonDocument.Parse(deleteBody!);
        var deletedIds = body.RootElement.GetProperty("delete");
        Assert.Equal(1, deletedIds.GetArrayLength());
        Assert.Equal("prompt-a", deletedIds[0].GetString());
    }

    [Fact]
    public async Task CancelPrompt_Running_InterruptsAndConfirmsAfterQueueRead()
    {
        var requests = new List<string>();
        var queueReads = 0;
        var client = new ComfyUiClient(new HttpClient(new FakeHandler(request =>
        {
            requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/queue")
            {
                queueReads++;
                return JsonResponse(queueReads == 1
                    ? "{\"queue_running\":[[0,\"prompt-a\",{}, {\"client_id\":\"client\"},[]]],\"queue_pending\":[]}"
                    : "{\"queue_running\":[],\"queue_pending\":[]}");
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/interrupt")
                return JsonResponse("{}");

            throw new InvalidOperationException("Unexpected HTTP request.");
        })), "http://127.0.0.1:8188");

        var result = await client.CancelPromptAsync("prompt-a", TestContext.Current.CancellationToken);

        Assert.Equal(ComfyUiCancellationResult.Confirmed, result);
        Assert.Equal(new[] { "GET /queue", "POST /interrupt", "GET /queue" }, requests);
    }

    [Fact]
    public async Task CancelPrompt_RunningPromptDisappearsAfterInterrupt_PollsUntilConfirmed()
    {
        var requests = new List<string>();
        var queueReads = 0;
        var client = new ComfyUiClient(new HttpClient(new FakeHandler(request =>
        {
            requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/queue")
            {
                queueReads++;
                return JsonResponse(queueReads < 3
                    ? "{\"queue_running\":[[0,\"prompt-a\",{}, {\"client_id\":\"client\"},[]]],\"queue_pending\":[[1,\"prompt-b\",{}, {\"client_id\":\"client\"},[]]]}"
                    : "{\"queue_running\":[],\"queue_pending\":[[1,\"prompt-b\",{}, {\"client_id\":\"client\"},[]]]}");
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/interrupt")
                return JsonResponse("{}");

            throw new InvalidOperationException("Unexpected HTTP request.");
        })), "http://127.0.0.1:8188");

        var result = await client.CancelPromptAsync("prompt-a", TestContext.Current.CancellationToken);

        Assert.Equal(ComfyUiCancellationResult.Confirmed, result);
        Assert.Equal(new[] { "GET /queue", "POST /interrupt", "GET /queue", "GET /queue" }, requests);
    }

    [Fact]
    public async Task CancelPrompt_TargetCompletedAndOtherPromptStartsBeforeInterrupt_TargetsOriginalPrompt()
    {
        var requests = new List<string>();
        string? runningPrompt = "prompt-a";
        string? interruptBody = null;
        var otherPromptInterrupted = false;
        var client = new ComfyUiClient(new HttpClient(new FakeHandler(request =>
        {
            requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/queue")
            {
                var running = runningPrompt is null
                    ? "[]"
                    : $"[[0,\"{runningPrompt}\",{{}}, {{\"client_id\":\"client\"}},[]]]";
                return JsonResponse($"{{\"queue_running\":{running},\"queue_pending\":[]}}");
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/interrupt")
            {
                interruptBody = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                runningPrompt = "prompt-b";
                if (string.IsNullOrEmpty(interruptBody))
                {
                    otherPromptInterrupted = true;
                    runningPrompt = null;
                }
                else
                {
                    using var body = JsonDocument.Parse(interruptBody);
                    if (body.RootElement.TryGetProperty("prompt_id", out var promptId) &&
                        promptId.GetString() == runningPrompt)
                    {
                        runningPrompt = null;
                    }
                }
                return JsonResponse("{}");
            }

            throw new InvalidOperationException("Unexpected HTTP request.");
        })), "http://127.0.0.1:8188");

        var result = await client.CancelPromptAsync("prompt-a", TestContext.Current.CancellationToken);

        Assert.Equal(ComfyUiCancellationResult.Confirmed, result);
        Assert.False(otherPromptInterrupted, "A global interrupt stopped replacement prompt B.");
        Assert.Equal("prompt-b", runningPrompt);
        Assert.Equal(new[] { "GET /queue", "POST /interrupt", "GET /queue" }, requests);
        using var interrupt = JsonDocument.Parse(interruptBody!);
        var property = Assert.Single(interrupt.RootElement.EnumerateObject());
        Assert.Equal("prompt_id", property.Name);
        Assert.Equal("prompt-a", property.Value.GetString());
    }

    [Fact]
    public async Task CancelPrompt_Absent_ReturnsAlreadyCompletedWithoutPost()
    {
        var requests = new List<string>();
        var client = new ComfyUiClient(new HttpClient(new FakeHandler(request =>
        {
            requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return JsonResponse("{\"queue_running\":[],\"queue_pending\":[]}");
        })), "http://127.0.0.1:8188");

        var result = await client.CancelPromptAsync("prompt-a", TestContext.Current.CancellationToken);

        Assert.Equal(ComfyUiCancellationResult.AlreadyCompleted, result);
        Assert.Equal(new[] { "GET /queue" }, requests);
    }

    [Fact]
    public async Task CancelPrompt_StillPresentAfterSuccessfulDelete_ThrowsWithoutSensitiveDetails()
    {
        var requests = new List<string>();
        var queueReads = 0;
        using var cts = new CancellationTokenSource();
        var client = new ComfyUiClient(new HttpClient(new FakeHandler(request =>
        {
            requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            if (request.Method == HttpMethod.Get)
            {
                queueReads++;
                if (queueReads == 4) cts.Cancel();
                return JsonResponse("{\"queue_running\":[],\"queue_pending\":[[0,\"prompt-a-secret\",{\"workflow\":\"workflow-secret\"},{\"client_id\":\"client\"},[]]]}");
            }
            return JsonResponse("{}");
        })), "http://127.0.0.1:8188");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.CancelPromptAsync("prompt-a-secret", cts.Token));

        Assert.Equal(new[] { "GET /queue", "POST /queue", "GET /queue", "GET /queue", "GET /queue" }, requests);
        Assert.Equal("ComfyUI prompt cancellation was not confirmed by the queue.", ex.Message);
        Assert.DoesNotContain("prompt-a-secret", ex.Message);
        Assert.DoesNotContain("workflow-secret", ex.Message);
    }

    [Fact]
    public async Task CancelPrompt_TargetAbsentWhileOtherPromptRunning_DoesNotInterruptOtherPrompt()
    {
        var requests = new List<string>();
        var client = new ComfyUiClient(new HttpClient(new FakeHandler(request =>
        {
            requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/interrupt")
                return JsonResponse("{}");
            return JsonResponse("{\"queue_running\":[[0,\"prompt-a-other\",{}, {\"client_id\":\"client\"},[]]],\"queue_pending\":[]}");
        })), "http://127.0.0.1:8188");

        var result = await client.CancelPromptAsync("prompt-a", TestContext.Current.CancellationToken);

        Assert.Equal(ComfyUiCancellationResult.AlreadyCompleted, result);
        Assert.Equal(new[] { "GET /queue" }, requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CancelPrompt_InvalidPromptId_ThrowsWithoutHttp(string? promptId)
    {
        var requestCount = 0;
        var client = new ComfyUiClient(new HttpClient(new FakeHandler(_ =>
        {
            requestCount++;
            return JsonResponse("{\"queue_running\":[],\"queue_pending\":[]}");
        })), "http://127.0.0.1:8188");

        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => client.CancelPromptAsync(promptId!, TestContext.Current.CancellationToken));

        Assert.Equal(0, requestCount);
    }

    [Fact]
    public async Task CancelPrompt_PreCanceled_ThrowsWithoutHttp()
    {
        var requestCount = 0;
        var client = new ComfyUiClient(new HttpClient(new FakeHandler(_ =>
        {
            requestCount++;
            return JsonResponse("{\"queue_running\":[],\"queue_pending\":[]}");
        })), "http://127.0.0.1:8188");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.CancelPromptAsync("prompt-a", cts.Token));

        Assert.Equal(0, requestCount);
    }

    [Fact]
    public async Task CancelPrompt_HttpFailure_DoesNotExposeResponseBody()
    {
        var client = ClientReturning(HttpStatusCode.InternalServerError,
            "{\"error\":\"prompt-a-secret workflow-secret api-key-secret\"}");

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.CancelPromptAsync("prompt-a-secret", TestContext.Current.CancellationToken));

        Assert.DoesNotContain("prompt-a-secret", ex.Message);
        Assert.DoesNotContain("workflow-secret", ex.Message);
        Assert.DoesNotContain("api-key-secret", ex.Message);
    }

    private static HttpResponseMessage JsonResponse(string body)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

    [Fact]
    public async Task Provider_Download_CreatesAssetsDirectoryAndSavesFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-media-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var files = new WorkspaceFiles(root);
            var store = new MediaTaskStore(files);
            var client = ClientWithHistoryAndFile(
                "{\"abc-123\": {\"outputs\": {\"9\": {\"images\": [{\"filename\": \"image_0001.png\", \"subfolder\": \"\", \"type\": \"output\"}]}}}}",
                [1, 2, 3]);
            var provider = new ComfyUiMediaProvider(client, store, files);
            var task = new MediaTask { PromptId = "abc-123", Status = MediaTaskStatus.Done };

            var saved = await provider.DownloadAsync(task);

            Assert.Equal("assets/image_0001.png", Assert.Single(saved));
            Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(Path.Combine(root, "assets", "image_0001.png")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Provider_Download_PreservesSpacesInFileName()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-media-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var files = new WorkspaceFiles(root);
            await files.MkdirAsync("assets");
            var store = new MediaTaskStore(files);
            var client = ClientWithHistoryAndFile(
                "{\"abc-123\": {\"outputs\": {\"9\": {\"images\": [{\"filename\": \"my image 0001.png\", \"subfolder\": \"\", \"type\": \"output\"}]}}}}",
                [4, 5, 6]);
            var provider = new ComfyUiMediaProvider(client, store, files);
            var task = new MediaTask { PromptId = "abc-123", Status = MediaTaskStatus.Done };

            var saved = await provider.DownloadAsync(task);

            Assert.Equal("assets/my image 0001.png", Assert.Single(saved));
            Assert.True(File.Exists(Path.Combine(root, "assets", "my image 0001.png")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Provider_Download_NoOutputs_DoesNotMarkTaskDone()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-media-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var files = new WorkspaceFiles(root);
            var store = new MediaTaskStore(files);
            var client = ClientWithHistoryAndFile("{\"abc-123\": {\"outputs\": {}}}", [1]);
            var provider = new ComfyUiMediaProvider(client, store, files);
            var task = new MediaTask { PromptId = "abc-123", Status = MediaTaskStatus.Running };

            await Assert.ThrowsAsync<InvalidOperationException>(() => provider.DownloadAsync(task));

            Assert.Equal(MediaTaskStatus.Running, task.Status);
            Assert.Empty(task.OutputPaths);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Provider_Submit_ConnectsWebSocketBeforePostingPrompt()
    {
        if (!OperatingSystem.IsWindows()) return;

        var portProbe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        portProbe.Start();
        var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
        portProbe.Stop();

        var baseUrl = $"http://127.0.0.1:{port}";
        var listener = new HttpListener();
        listener.Prefixes.Add(baseUrl + "/");
        listener.Start();
        var accepted = false;
        var acceptedBeforePrompt = false;
        var releaseServer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverTask = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            accepted = true;
            var socket = await context.AcceptWebSocketAsync(null);
            await releaseServer.Task;
            await socket.WebSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "test done", CancellationToken.None);
        });

        var root = Path.Combine(Path.GetTempPath(), "cf-media-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var files = new WorkspaceFiles(root);
            var store = new MediaTaskStore(files);
            var client = new ComfyUiClient(new HttpClient(new FakeHandler(_ =>
            {
                acceptedBeforePrompt = accepted;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"prompt_id\":\"abc-123\"}", Encoding.UTF8, "application/json"),
                };
            })), baseUrl);
            var provider = new ComfyUiMediaProvider(client, store, files);

            var task = await provider.SubmitAsync(MediaTaskType.TextToImage, "test", JsonDocument.Parse("{}"));

            Assert.True(acceptedBeforePrompt, "WebSocket must be listening before /prompt is submitted.");
            releaseServer.TrySetResult();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
            await provider.WaitForCompletionAsync(task, TestContext.Current.CancellationToken);
        }
        finally
        {
            releaseServer.TrySetResult();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
            listener.Stop();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Provider_SubmitFailure_MarksTaskError()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-media-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var files = new WorkspaceFiles(root);
            var store = new MediaTaskStore(files);
            var provider = new ComfyUiMediaProvider(
                ClientReturning(HttpStatusCode.BadRequest, "{\"error\":\"workflow rejected\"}"), store, files);

            await Assert.ThrowsAsync<HttpRequestException>(() => provider.SubmitAsync(
                MediaTaskType.TextToImage, "một bức tranh", JsonDocument.Parse("{}")));

            var task = Assert.Single(await store.ListAsync());
            Assert.Equal(MediaTaskStatus.Error, task.Status);
            Assert.Contains("workflow rejected", task.ErrorMessage);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Provider_ExternalPersistence_UsesLeaseForSubmitListenerAndDownload()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "cf-media-lease-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await using var server = ControlledWebSocketServer.Start();
        await using var automation = new AutomationManager(
            new ProjectStore(Path.Combine(root, "workspaces")), new ExternalMcpUnusedChatClient());
        var files = new TrackingWorkspaceFiles(new WorkspaceFiles(root), () => LeaseHeld(automation));
        var store = new MediaTaskStore(files);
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
        var provider = new ComfyUiMediaProvider(client, store, files, automation.AcquireAgentRunLockAsync);
        try
        {
            var task = await provider.SubmitAsync(MediaTaskType.TextToImage, "test", JsonDocument.Parse("{}"));
            await server.Connected.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await server.SendExecutionSuccessAsync("abc-123");
            await WaitForListenerAsync(provider, task);

            var saved = await provider.DownloadAsync(task);

            Assert.Equal("assets/image.png", Assert.Single(saved));
            Assert.NotEmpty(files.Operations);
            var leasedOperations = files.Operations.Where(operation =>
                operation.Operation.Contains("mediaTasks/", StringComparison.Ordinal) ||
                operation.Operation.StartsWith("rename:", StringComparison.Ordinal)).ToArray();
            Assert.NotEmpty(leasedOperations);
            Assert.All(leasedOperations, operation => Assert.True(operation.LeaseHeld, operation.Operation));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Provider_DownloadCancel_RemovesStagedAndPublishedOutputs()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-media-staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var files = new WorkspaceFiles(root);
        var store = new MediaTaskStore(files);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new ComfyUiClient(new HttpClient(new AsyncFakeHandler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath == "/history/abc-123")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"abc-123\":{\"outputs\":{\"9\":{\"images\":[" +
                        "{\"filename\":\"first.png\",\"subfolder\":\"\",\"type\":\"output\"}," +
                        "{\"filename\":\"second.png\",\"subfolder\":\"\",\"type\":\"output\"}]}}}}",
                        Encoding.UTF8, "application/json"),
                };
            }
            if (request.RequestUri.AbsolutePath == "/view")
            {
                if (request.RequestUri.Query.Contains("second.png", StringComparison.Ordinal))
                {
                    secondStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        })), "http://127.0.0.1:8188");
        var provider = new ComfyUiMediaProvider(client, store, files);
        var task = new MediaTask { PromptId = "abc-123", Status = MediaTaskStatus.Done };
        using var cancellation = new CancellationTokenSource();
        try
        {
            var pending = provider.DownloadAsync(task, cancellation.Token);
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cancellation.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));

            Assert.False(File.Exists(Path.Combine(root, "assets", "first.png")));
            Assert.False(Directory.Exists(Path.Combine(root, "assets", ".staging")));
            Assert.Empty(task.OutputPaths);
            Assert.NotEqual(MediaTaskStatus.Done, task.Status);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Provider_ListenerCancellation_AwaitsAndBlocksLateDone()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "cf-media-listener-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await using var server = ControlledWebSocketServer.Start();
        var files = new WorkspaceFiles(root);
        var store = new MediaTaskStore(files);
        var client = new ComfyUiClient(new HttpClient(new AsyncFakeHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"prompt_id\":\"abc-123\"}", Encoding.UTF8, "application/json"),
            }))), server.BaseUrl);
        var provider = new ComfyUiMediaProvider(client, store, files);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var task = await provider.SubmitAsync(
                MediaTaskType.TextToImage, "test", JsonDocument.Parse("{}"), cancellation.Token);
            await server.Connected.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cancellation.CancelAsync();
            await WaitForListenerAsync(provider, task);
            await server.SendExecutionSuccessAsync("abc-123");
            await Task.Delay(100, TestContext.Current.CancellationToken);

            var persisted = await store.LoadAsync(task.Id);

            Assert.NotEqual(MediaTaskStatus.Done, persisted.Status);
            Assert.Empty(persisted.OutputPaths);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static bool LeaseHeld(AutomationManager automation)
    {
        var semaphore = (SemaphoreSlim)typeof(AutomationManager).GetField(
            "_agentRunLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(automation)!;
        return semaphore.CurrentCount == 0;
    }

    private static Task WaitForListenerAsync(ComfyUiMediaProvider provider, MediaTask task) =>
        provider.WaitForCompletionAsync(task, TestContext.Current.CancellationToken);

    [Fact]
    public async Task MediaTaskStore_SaveLoadListDelete_Works()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-media-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new MediaTaskStore(new WorkspaceFiles(root));
            var task = new MediaTask { Type = MediaTaskType.TextToImage, Prompt = "bờ sông", Status = MediaTaskStatus.Running };
            await store.SaveAsync(task);

            var loaded = await store.LoadAsync(task.Id);
            Assert.Equal("bờ sông", loaded.Prompt);
            Assert.Equal(MediaTaskStatus.Running, loaded.Status);

            var list = await store.ListAsync();
            Assert.Single(list);

            await store.DeleteAsync(task.Id);
            Assert.Empty(await store.ListAsync());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}

internal sealed class AsyncFakeHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

    internal AsyncFakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) =>
        _responder = responder;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken) => _responder(request, cancellationToken);
}

internal sealed class TrackingWorkspaceFiles : IWorkspaceFiles
{
    private readonly IWorkspaceFiles _inner;
    private readonly Func<bool> _leaseHeld;

    internal TrackingWorkspaceFiles(IWorkspaceFiles inner, Func<bool> leaseHeld)
    {
        _inner = inner;
        _leaseHeld = leaseHeld;
    }

    internal List<(string Operation, bool LeaseHeld)> Operations { get; } = [];
    internal Func<string, object?, Task>? BeforeWriteJson { get; set; }
    public string RootDirectory => _inner.RootDirectory;

    private void Track(string operation) => Operations.Add((operation, _leaseHeld()));

    public Task<(string Directory, IReadOnlyList<WorkspaceEntry> Entries)> ListAsync(
        string path = "", CancellationToken ct = default) => _inner.ListAsync(path, ct);
    public Task<string> ReadTextAsync(string path, CancellationToken ct = default) => _inner.ReadTextAsync(path, ct);
    public Task<byte[]> ReadBytesAsync(string path, CancellationToken ct = default) => _inner.ReadBytesAsync(path, ct);

    public async Task WriteBytesAsync(string path, byte[] content, bool exclusive = false, CancellationToken ct = default)
    {
        Track("write:" + path);
        await _inner.WriteBytesAsync(path, content, exclusive, ct);
    }

    public Task<T> ReadJsonAsync<T>(string path, CancellationToken ct = default)
    {
        Track("read:" + path);
        return _inner.ReadJsonAsync<T>(path, ct);
    }

    public Task WriteAsync(string path, string content, bool exclusive = false, CancellationToken ct = default)
    {
        Track("write:" + path);
        return _inner.WriteAsync(path, content, exclusive, ct);
    }

    public async Task WriteJsonAsync<T>(string path, T data, bool exclusive = false, CancellationToken ct = default)
    {
        Track("write:" + path);
        if (BeforeWriteJson is not null) await BeforeWriteJson(path, data);
        await _inner.WriteJsonAsync(path, data, exclusive, ct);
    }

    public Task RenameAsync(string path, string target, CancellationToken ct = default)
    {
        Track("rename:" + path + "->" + target);
        return _inner.RenameAsync(path, target, ct);
    }

    public Task RemoveAsync(string path, bool recursive = false, CancellationToken ct = default) =>
        _inner.RemoveAsync(path, recursive, ct);
    public Task MkdirAsync(string path, CancellationToken ct = default) => _inner.MkdirAsync(path, ct);
}

internal sealed class ControlledWebSocketServer : IAsyncDisposable
{
    private readonly HttpListener _listener;
    private readonly Task _serverTask;
    private readonly TaskCompletionSource _dispose = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebSocket? _socket;

    private ControlledWebSocketServer(string baseUrl)
    {
        BaseUrl = baseUrl;
        _listener = new HttpListener();
        _listener.Prefixes.Add(baseUrl + "/");
        _listener.Start();
        _serverTask = Task.Run(RunAsync);
    }

    internal string BaseUrl { get; }
    internal TaskCompletionSource Connected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal static ControlledWebSocketServer Start()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return new ControlledWebSocketServer($"http://127.0.0.1:{port}");
    }

    internal async Task SendExecutionSuccessAsync(string promptId)
    {
        if (_socket is null || _socket.State != WebSocketState.Open) return;
        var json = $"{{\"type\":\"execution_success\",\"data\":{{\"prompt_id\":\"{promptId}\"}}}}";
        try
        {
            await _socket.SendAsync(
                new ArraySegment<byte>(Encoding.UTF8.GetBytes(json)),
                WebSocketMessageType.Text,
                endOfMessage: true,
                CancellationToken.None);
        }
        catch (Exception error) when (error is WebSocketException or ObjectDisposedException or IOException)
        {
            // A correctly canceled client may already have closed its owned socket.
        }
    }

    private async Task RunAsync()
    {
        try
        {
            var context = await _listener.GetContextAsync();
            var accepted = await context.AcceptWebSocketAsync(null);
            _socket = accepted.WebSocket;
            Connected.TrySetResult();
            await _dispose.Task;
        }
        catch (Exception error) when (error is HttpListenerException or ObjectDisposedException or WebSocketException)
        {
            Connected.TrySetException(error);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _dispose.TrySetResult();
        try
        {
            if (_socket?.State == WebSocketState.Open)
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "test complete", CancellationToken.None);
        }
        catch (Exception error) when (error is WebSocketException or ObjectDisposedException or IOException)
        {
        }
        _socket?.Dispose();
        _listener.Stop();
        await _serverTask.WaitAsync(TimeSpan.FromSeconds(2));
    }
}
