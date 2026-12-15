using System.Net.Http.Json;
using System.Text.Json;

namespace CreatorFlow.Core.Media;

/// <summary>
/// Minimal REST client for a local ComfyUI server (bare paths, NOT /api):
/// submit workflow (/prompt), read outputs (/history), download files (/view),
/// upload input image (/upload/image).
/// </summary>
public sealed class ComfyUiClient
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;

    /// <summary>Base URL with the WebSocket scheme derived from the base URL (http→ws, https→wss).</summary>
    public string BaseUrlForWebSocket => _baseUrl
        .Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase)
        .Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase);

    /// <summary>Binds the client to an <see cref="HttpClient"/> and a base URL (e.g. http://127.0.0.1:8188).</summary>
    public ComfyUiClient(HttpClient http, string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        _http = http;
        _baseUrl = baseUrl.TrimEnd('/');
    }

    /// <summary>
    /// Submits a workflow and returns the provider <c>prompt_id</c>.
    /// Throws with the detailed <c>node_errors</c> content when ComfyUI rejects
    /// the workflow, or <see cref="HttpRequestException"/> on HTTP failure.
    /// </summary>
    public async Task<string> SubmitPromptAsync(JsonDocument workflow, string clientId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workflow);

        var response = await _http.PostAsJsonAsync($"{_baseUrl}/prompt",
            new { prompt = workflow.RootElement, client_id = clientId }, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        var doc = JsonDocument.Parse(body);

        if (doc.RootElement.TryGetProperty("node_errors", out var errors)
            && errors.ValueKind == JsonValueKind.Object && errors.EnumerateObject().Any())
        {
            throw new InvalidOperationException($"ComfyUI workflow validation failed: {errors}");
        }

        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"ComfyUI /prompt failed ({(int)response.StatusCode}): {body}");

        return doc.RootElement.GetProperty("prompt_id").GetString()!;
    }

    /// <summary>Cancels a queued or running prompt after confirming its queue state.</summary>
    public async Task<ComfyUiCancellationResult> CancelPromptAsync(string promptId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(promptId);
        ct.ThrowIfCancellationRequested();

        var state = await GetQueuePromptStateAsync(promptId, ct);
        if (state is null)
            return ComfyUiCancellationResult.AlreadyCompleted;

        using var response = state == PromptQueueState.Pending
            ? await _http.PostAsJsonAsync($"{_baseUrl}/queue", new { delete = new[] { promptId } }, ct)
            : await _http.PostAsJsonAsync($"{_baseUrl}/interrupt", new { prompt_id = promptId }, ct);
        response.EnsureSuccessStatusCode();

        try
        {
            // ComfyUI may remove an interrupted prompt asynchronously; the caller's token bounds confirmation.
            while (await GetQueuePromptStateAsync(promptId, ct) is not null)
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("ComfyUI prompt cancellation was not confirmed by the queue.");
        }

        return ComfyUiCancellationResult.Confirmed;
    }

    private async Task<PromptQueueState?> GetQueuePromptStateAsync(string promptId, CancellationToken ct)
    {
        using var queue = await _http.GetFromJsonAsync<JsonDocument>($"{_baseUrl}/queue", ct)
            ?? throw new JsonException("ComfyUI returned an empty queue response.");

        if (ContainsPrompt(queue.RootElement.GetProperty("queue_pending"), promptId))
            return PromptQueueState.Pending;
        if (ContainsPrompt(queue.RootElement.GetProperty("queue_running"), promptId))
            return PromptQueueState.Running;
        return null;
    }

    private static bool ContainsPrompt(JsonElement entries, string promptId)
    {
        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.GetArrayLength() > 1
                && entry[1].ValueKind == JsonValueKind.String
                && string.Equals(entry[1].GetString(), promptId, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private enum PromptQueueState
    {
        Pending,
        Running,
    }

    /// <summary>
    /// Returns output file paths of a completed prompt in the form
    /// <c>subfolder/filename (type)</c> (e.g. <c>/image_0001.png (output)</c>).
    /// </summary>
    public async Task<IReadOnlyList<string>> GetOutputPathsAsync(string promptId, CancellationToken ct = default)
    {
        var history = await _http.GetFromJsonAsync<JsonDocument>($"{_baseUrl}/history/{promptId}", ct)
            ?? throw new JsonException("ComfyUI returned an empty history response.");
        var paths = new List<string>();

        if (!history.RootElement.TryGetProperty(promptId, out var entry)
            || !entry.TryGetProperty("outputs", out var outputs))
            return paths;

        foreach (var node in outputs.EnumerateObject())
        {
            foreach (var collectionName in new[] { "images", "gifs", "videos" })
            {
                if (!node.Value.TryGetProperty(collectionName, out var outputsOfType))
                    continue;

                foreach (var output in outputsOfType.EnumerateArray())
                {
                    var filename = output.GetProperty("filename").GetString()!;
                    var subfolder = output.GetProperty("subfolder").GetString()!;
                    var type = output.GetProperty("type").GetString()!;
                    paths.Add($"{subfolder}/{filename} ({type})");
                }
            }
        }

        return paths;
    }

    /// <summary>Downloads an output file returned by <see cref="GetOutputPathsAsync"/>.</summary>
    public async Task<byte[]> DownloadAsync(string outputPath, CancellationToken ct = default)
    {
        var separator = outputPath.LastIndexOf(" (", StringComparison.Ordinal);
        var pathPart = separator >= 0 ? outputPath[..separator] : outputPath;
        var typePart = separator >= 0 ? outputPath[(separator + 2)..].TrimEnd(')') : "output";

        var normalizedPath = pathPart.Replace('\\', '/');
        var filename = normalizedPath[(normalizedPath.LastIndexOf('/') + 1)..];
        var lastSlash = normalizedPath.LastIndexOf('/');
        var subfolder = lastSlash > 0 ? normalizedPath[..lastSlash] : "";
        var url = $"{_baseUrl}/view?filename={Uri.EscapeDataString(filename)}&subfolder={Uri.EscapeDataString(subfolder)}&type={Uri.EscapeDataString(typePart)}";

        var response = await _http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>Uploads an input image (used by img2img workflows).</summary>
    public async Task UploadImageAsync(string filePath, CancellationToken ct = default)
    {
        using var content = new MultipartFormDataContent();
        var bytes = await File.ReadAllBytesAsync(filePath, ct);
        content.Add(new ByteArrayContent(bytes), "image", Path.GetFileName(filePath));

        var response = await _http.PostAsync($"{_baseUrl}/upload/image", content, ct);
        response.EnsureSuccessStatusCode();
    }
}
