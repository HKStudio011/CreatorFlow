using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CreatorFlow.Core.Media;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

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

            await provider.SubmitAsync(MediaTaskType.TextToImage, "test", JsonDocument.Parse("{}"));

            Assert.True(acceptedBeforePrompt, "WebSocket must be listening before /prompt is submitted.");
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
