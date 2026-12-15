using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Media;

/// <summary>
/// Coordinates a ComfyUI generation: submit workflow, listen to WebSocket
/// progress, and download resulting assets into the project's <c>assets/</c>.
/// </summary>
public sealed class ComfyUiMediaProvider : IMediaProvider, IMediaInputProvider, IMediaProviderListener, IMediaProviderCancellation
{
    private static readonly IDisposable NoopLease = new NoopDisposable();
    private readonly ComfyUiClient _client;
    private readonly MediaTaskStore _store;
    private readonly IWorkspaceFiles _files;
    private readonly Func<CancellationToken, Task<IDisposable>> _mutationLeaseFactory;
    private readonly string _clientId = Guid.NewGuid().ToString("N");
    private readonly string _wsBaseUrl;
    private readonly object _listenerSync = new();
    private readonly Dictionary<string, Task> _listeners = new(StringComparer.Ordinal);

    /// <summary>Binds the provider to a REST client, task store, and project file service.</summary>
    public ComfyUiMediaProvider(
        ComfyUiClient client,
        MediaTaskStore store,
        IWorkspaceFiles files,
        Func<CancellationToken, Task<IDisposable>>? mutationLeaseFactory = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(files);
        _client = client;
        _store = store;
        _files = files;
        _mutationLeaseFactory = mutationLeaseFactory ?? (_ => Task.FromResult(NoopLease));
        _wsBaseUrl = client.BaseUrlForWebSocket;
    }

    /// <inheritdoc />
    public async Task<MediaTask> SubmitAsync(MediaTaskType type, string prompt, JsonDocument workflow, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            throw new ArgumentException("Prompt must not be empty.", nameof(prompt));

        var task = new MediaTask { Type = type, Prompt = prompt };
        await SaveTaskAsync(task, ct).ConfigureAwait(false);

        ClientWebSocket? socket = null;
        var listenerCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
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
            await SaveTaskAsync(task, ct).ConfigureAwait(false);

            TrackListener(task, listenerCancellation, socket);
            socket = null; // ownership transferred to the listener
            listenerCancellation = null;
            return task;
        }
        catch (Exception ex)
        {
            socket?.Dispose();
            listenerCancellation?.Dispose();
            if (!ct.IsCancellationRequested)
            {
                task.Status = MediaTaskStatus.Error;
                task.ErrorMessage = ex.Message;
                await SaveTaskAsync(task, ct).ConfigureAwait(false);
            }
            throw;
        }
    }

    /// <inheritdoc />
    public Task<ComfyUiCancellationResult> CancelAsync(MediaTask task, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        return string.IsNullOrWhiteSpace(task.PromptId)
            ? Task.FromResult(ComfyUiCancellationResult.AlreadyCompleted)
            : _client.CancelPromptAsync(task.PromptId, ct);
    }

    /// <inheritdoc />
    public async Task WaitForCompletionAsync(MediaTask task, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        Task? listener;
        lock (_listenerSync)
            _listeners.TryGetValue(task.Id, out listener);
        if (listener is not null)
            await listener.WaitAsync(ct).ConfigureAwait(false);
    }

    private void TrackListener(
        MediaTask task,
        CancellationTokenSource listenerCancellation,
        ClientWebSocket? connectedSocket)
    {
        var listener = ListenProgressAsync(task, listenerCancellation.Token, connectedSocket);
        lock (_listenerSync)
            _listeners[task.Id] = listener;
        _ = listener.ContinueWith(
            completed =>
            {
                lock (_listenerSync)
                    _listeners.Remove(task.Id);
                listenerCancellation.Dispose();
                if (completed.IsFaulted) _ = completed.Exception;
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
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

                await SaveTaskAsync(task, ct).ConfigureAwait(false);
                if (update is ComfyUiProgressResult.Completed or ComfyUiProgressResult.Failed)
                    return;
            }

            if (!ct.IsCancellationRequested && task.Status == MediaTaskStatus.Running)
            {
                task.Status = MediaTaskStatus.Error;
                task.ErrorMessage = "Kết nối WebSocket với ComfyUI đã đóng trước khi generation hoàn tất.";
                await SaveTaskAsync(task, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The server-side generation may still finish; owned local listening/writes stop here.
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            task.Status = MediaTaskStatus.Error;
            task.ErrorMessage = ex.Message;
            await SaveTaskAsync(task, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<string> UploadInputAsync(string absolutePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(absolutePath);
        await _client.UploadImageAsync(absolutePath, ct).ConfigureAwait(false);
        return Path.GetFileName(absolutePath);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> DownloadAsync(MediaTask task, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(task.PromptId);
        var paths = await _client.GetOutputPathsAsync(task.PromptId, ct).ConfigureAwait(false);
        if (paths.Count == 0)
            throw new InvalidOperationException("ComfyUI chưa có output cho task này. Generation có thể vẫn đang chạy.");

        var outputNames = paths.Select(OutputFileName).ToArray();
        if (outputNames.Distinct(PathComparer).Count() != outputNames.Length)
            throw new InvalidOperationException("ComfyUI returned duplicate output file names.");
        var workRelative = $"assets/.staging/{task.Id}";
        var staged = new List<(string Source, string Target)>(outputNames.Length);
        var published = new List<string>(outputNames.Length);
        try
        {
            await _files.MkdirAsync("assets", ct).ConfigureAwait(false);
            await _files.MkdirAsync("assets/.staging", ct).ConfigureAwait(false);
            await _files.MkdirAsync(workRelative, ct).ConfigureAwait(false);
            for (var index = 0; index < paths.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var bytes = await _client.DownloadAsync(paths[index], ct).ConfigureAwait(false);
                var stagePath = $"{workRelative}/{index:D4}-{outputNames[index]}";
                await _files.WriteBytesAsync(stagePath, bytes, exclusive: true, ct).ConfigureAwait(false);
                staged.Add((stagePath, "assets/" + outputNames[index]));
            }

            using (await _mutationLeaseFactory(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                foreach (var entry in staged)
                {
                    var absolute = WorkspacePaths.ResolveWithinNoReparsePoints(_files.RootDirectory, entry.Target);
                    if (File.Exists(absolute) || Directory.Exists(absolute))
                        throw new IOException($"Media output already exists: '{entry.Target}'.");
                }

                foreach (var entry in staged)
                {
                    ct.ThrowIfCancellationRequested();
                    await _files.RenameAsync(entry.Source, entry.Target, ct).ConfigureAwait(false);
                    published.Add(entry.Target);
                }

                ct.ThrowIfCancellationRequested();
                task.OutputPaths = published;
                task.Status = MediaTaskStatus.Done;
                await _store.SaveAsync(task).ConfigureAwait(false);
            }

            await TryCleanupStagingAsync(workRelative).ConfigureAwait(false);
            return published;
        }
        catch (Exception ex)
        {
            task.OutputPaths = [];
            task.Status = MediaTaskStatus.Error;
            task.ErrorMessage = ex.Message;
            await TryCleanupPublishedAsync(published).ConfigureAwait(false);
            await TryCleanupStagingAsync(workRelative).ConfigureAwait(false);
            if (!ct.IsCancellationRequested)
                await SaveTaskAsync(task, ct).ConfigureAwait(false);
            throw;
        }
    }

    private async Task SaveTaskAsync(MediaTask task, CancellationToken ct)
    {
        using var lease = await _mutationLeaseFactory(ct).ConfigureAwait(false);
        await _store.SaveAsync(task).ConfigureAwait(false);
    }

    private async Task TryCleanupStagingAsync(string workRelative)
    {
        try { await _files.RemoveAsync(workRelative, recursive: true, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception) { }
        try { await _files.RemoveAsync("assets/.staging", recursive: false, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception) { }
    }

    private async Task TryCleanupPublishedAsync(IEnumerable<string> published)
    {
        foreach (var path in published)
        {
            try { await _files.RemoveAsync(path, recursive: false, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { }
        }
    }

    private static string OutputFileName(string path)
    {
        var separator = path.LastIndexOf(" (", StringComparison.Ordinal);
        var pathPart = separator >= 0 ? path[..separator] : path;
        var fileName = Path.GetFileName(pathPart.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or "..")
            throw new InvalidOperationException("ComfyUI returned an invalid output file name.");
        return fileName;
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }
}
