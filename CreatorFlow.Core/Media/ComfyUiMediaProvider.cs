using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Media;

/// <summary>
/// Coordinates a ComfyUI generation: submit workflow, listen to WebSocket
/// progress, and download resulting assets into the project's <c>assets/</c>.
/// </summary>
public sealed class ComfyUiMediaProvider : IMediaProvider
{
    private readonly ComfyUiClient _client;
    private readonly MediaTaskStore _store;
    private readonly IWorkspaceFiles _files;
    private readonly string _clientId = Guid.NewGuid().ToString("N");
    private readonly string _wsBaseUrl;

    /// <summary>Binds the provider to a REST client, task store, and project file service.</summary>
    public ComfyUiMediaProvider(ComfyUiClient client, MediaTaskStore store, IWorkspaceFiles files)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(files);
        _client = client;
        _store = store;
        _files = files;
        _wsBaseUrl = client.BaseUrlForWebSocket;
    }

    /// <inheritdoc />
    public async Task<MediaTask> SubmitAsync(MediaTaskType type, string prompt, JsonDocument workflow, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            throw new ArgumentException("Prompt must not be empty.", nameof(prompt));

        var task = new MediaTask { Type = type, Prompt = prompt };
        await _store.SaveAsync(task).ConfigureAwait(false);

        ClientWebSocket? socket = null;
        try
        {
            // Listen before submitting so a fast generation cannot finish before
            // its execution_success message has a connected receiver.
            try
            {
                socket = new ClientWebSocket();
                await socket.ConnectAsync(new Uri(_wsBaseUrl + "/ws?clientId=" + _clientId), ct).ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
                // Some ComfyUI-compatible backends are REST-only. Submit anyway;
                // the listener will retry and surface a clear error if WS is required.
                socket?.Dispose();
                socket = null;
            }

            task.PromptId = await _client.SubmitPromptAsync(workflow, _clientId, ct).ConfigureAwait(false);
            task.Status = MediaTaskStatus.Running;
            await _store.SaveAsync(task).ConfigureAwait(false);

            _ = ListenProgressAsync(task, CancellationToken.None, socket);
            socket = null; // ownership transferred to the listener
            return task;
        }
        catch (Exception ex)
        {
            socket?.Dispose();
            task.Status = MediaTaskStatus.Error;
            task.ErrorMessage = ex.Message;
            await _store.SaveAsync(task).ConfigureAwait(false);
            throw;
        }
    }

    private async Task ListenProgressAsync(MediaTask task, CancellationToken ct, ClientWebSocket? connectedSocket = null)
    {
        try
        {
            using var ws = connectedSocket ?? new ClientWebSocket();
            if (connectedSocket is null)
                await ws.ConnectAsync(new Uri(_wsBaseUrl + "/ws?clientId=" + _clientId), ct);
            var buffer = new byte[8192];
            using var messageBytes = new MemoryStream();

            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                    break;

                // ComfyUI also sends binary image previews on the same socket.
                if (result.MessageType == WebSocketMessageType.Binary)
                    continue;

                messageBytes.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                    continue;

                var json = Encoding.UTF8.GetString(messageBytes.ToArray());
                messageBytes.SetLength(0);
                var update = ComfyUiProgress.Apply(task, json);
                if (update == ComfyUiProgressResult.None)
                    continue;

                await _store.SaveAsync(task).ConfigureAwait(false);
                if (update is ComfyUiProgressResult.Completed or ComfyUiProgressResult.Failed)
                    return;
            }

            if (!ct.IsCancellationRequested && task.Status == MediaTaskStatus.Running)
            {
                task.Status = MediaTaskStatus.Error;
                task.ErrorMessage = "Kết nối WebSocket với ComfyUI đã đóng trước khi generation hoàn tất.";
                await _store.SaveAsync(task).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The server-side generation may still finish; leave the last persisted state intact.
        }
        catch (Exception ex)
        {
            task.Status = MediaTaskStatus.Error;
            task.ErrorMessage = ex.Message;
            await _store.SaveAsync(task).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> DownloadAsync(MediaTask task, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(task.PromptId);

        var paths = await _client.GetOutputPathsAsync(task.PromptId, ct).ConfigureAwait(false);
        if (paths.Count == 0)
            throw new InvalidOperationException("ComfyUI chưa có output cho task này. Generation có thể vẫn đang chạy.");

        var saved = new List<string>();
        await _files.MkdirAsync("assets").ConfigureAwait(false);

        foreach (var path in paths)
        {
            var bytes = await _client.DownloadAsync(path, ct).ConfigureAwait(false);
            var separator = path.LastIndexOf(" (", StringComparison.Ordinal);
            var pathPart = separator >= 0 ? path[..separator] : path;
            var fileName = Path.GetFileName(pathPart.Replace('\\', '/'));
            var target = "assets/" + fileName;
            await _files.WriteBytesAsync(target, bytes, exclusive: true, ct).ConfigureAwait(false);
            saved.Add(target);
        }

        task.OutputPaths = saved;
        task.Status = MediaTaskStatus.Done;
        await _store.SaveAsync(task).ConfigureAwait(false);
        return saved;
    }
}
