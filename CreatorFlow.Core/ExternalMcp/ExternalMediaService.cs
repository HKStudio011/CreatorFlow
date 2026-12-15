using System.Text.Json;
using CreatorFlow.Core.Media;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.ExternalMcp;

/// <summary>Validated input for one external media generation task.</summary>
/// <param name="Kind">Canonical media kind: image or video.</param>
/// <param name="WorkflowId">Server-allowlisted built-in workflow identifier.</param>
/// <param name="Prompt">Trimmed generation prompt.</param>
/// <param name="InputAssetPath">Optional guarded project-relative input asset.</param>
public sealed record ExternalMediaTaskPayload(
    string Kind,
    string WorkflowId,
    string Prompt,
    string? InputAssetPath);

internal delegate IMediaProvider ExternalMediaProviderFactory(
    IWorkspaceFiles files,
    Func<CancellationToken, Task<IDisposable>> mutationLeaseFactory);

/// <summary>Runs bounded media generation through the configured media provider.</summary>
public sealed class ExternalMediaService
{
    private static readonly HashSet<string> InputImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp",
    };
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan RemoteCancellationTimeout = TimeSpan.FromSeconds(10);
    private static readonly HttpClient ProviderHttpClient = new();
    private readonly AppSettings _settings;
    private readonly ExternalMediaProviderFactory _providerFactory;

    /// <summary>Binds external generation to application-owned provider configuration.</summary>
    public ExternalMediaService(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        _providerFactory = (files, mutationLeaseFactory) => new ComfyUiMediaProvider(
            new ComfyUiClient(ProviderHttpClient, _settings.ComfyUiUrl),
            new MediaTaskStore(files),
            files,
            mutationLeaseFactory);
    }

    internal ExternalMediaService(
        AppSettings settings,
        ExternalMediaProviderFactory providerFactory)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(providerFactory);
        _settings = settings;
        _providerFactory = providerFactory;
    }

    /// <summary>Validates and maps one external generation request before a task is persisted.</summary>
    public ExternalMediaTaskPayload Prepare(
        IWorkspaceFiles files,
        string kind,
        string workflowId,
        string prompt,
        string? inputAssetPath)
    {
        ArgumentNullException.ThrowIfNull(files);
        ValidateProviderConfiguration();
        var canonicalKind = kind?.Trim().ToLowerInvariant() switch
        {
            "image" => "image",
            "video" => "video",
            _ => throw new ArgumentException("Media kind must be 'image' or 'video'.", nameof(kind)),
        };
        var canonicalWorkflow = ResolveWorkflowId(canonicalKind, workflowId, inputAssetPath is not null);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        ValidateBuiltInWorkflowAbsent(files, canonicalWorkflow);
        if (inputAssetPath is not null) ValidateInputAsset(files, inputAssetPath);
        return new ExternalMediaTaskPayload(
            canonicalKind, canonicalWorkflow, prompt.Trim(), inputAssetPath);
    }

    /// <summary>Executes one owned media generation task with cooperative cancellation.</summary>
    public async Task<ExternalTaskResult> RunAsync(
        ExternalTask task,
        object? payload,
        ExternalTaskExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(context);
        if (task.Type != ExternalTaskType.Media || payload is not ExternalMediaTaskPayload request)
            throw new ArgumentException("The external task payload does not match its category.", nameof(payload));
        cancellationToken.ThrowIfCancellationRequested();
        ValidateProviderConfiguration();
        var files = context.Files;
        IMediaProvider? provider = null;
        MediaTaskStore? store = null;
        MediaTask? mediaTask = null;
        var completed = false;
        try
        {
            using (await context.AcquireMutationLeaseAsync(cancellationToken).ConfigureAwait(false))
            {
                ValidateBuiltInWorkflowAbsent(files, request.WorkflowId);
                if (request.InputAssetPath is not null) ValidateInputAsset(files, request.InputAssetPath);
            }

            provider = _providerFactory(files, context.AcquireMutationLeaseAsync)
                ?? throw new InvalidOperationException("The configured media provider is unavailable.");
            string? uploadedImageName = null;
            if (request.InputAssetPath is not null)
            {
                if (provider is not IMediaInputProvider inputProvider)
                    throw new InvalidOperationException("The media provider does not accept input images.");
                var absoluteInput = ValidateInputAsset(files, request.InputAssetPath);
                uploadedImageName = await inputProvider.UploadInputAsync(absoluteInput, cancellationToken)
                    .ConfigureAwait(false);
            }

            var type = (request.Kind, request.InputAssetPath is null) switch
            {
                ("image", true) => MediaTaskType.TextToImage,
                ("image", false) => MediaTaskType.ImageToImage,
                ("video", true) => MediaTaskType.TextToVideo,
                ("video", false) => MediaTaskType.ImageToVideo,
                _ => throw new ArgumentException("The media task kind is invalid.", nameof(payload)),
            };
            using var workflow = WorkflowTemplates.CreateBuiltIn(
                request.WorkflowId, request.Prompt, uploadedImageName);
            mediaTask = await provider.SubmitAsync(type, request.Prompt, workflow, cancellationToken)
                .ConfigureAwait(false);
            mediaTask.Workflow = request.WorkflowId;
            if (request.InputAssetPath is not null)
                mediaTask.Params["inputAssetPath"] = request.InputAssetPath;
            store = new MediaTaskStore(files);
            using (await context.AcquireMutationLeaseAsync(cancellationToken).ConfigureAwait(false))
            {
                await store.SaveAsync(mediaTask).ConfigureAwait(false);
            }
            await context.ReportProgressAsync(0.1, ct: cancellationToken).ConfigureAwait(false);

            while (mediaTask.Status is MediaTaskStatus.Pending or MediaTaskStatus.Running)
            {
                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
                using (await context.AcquireMutationLeaseAsync(cancellationToken).ConfigureAwait(false))
                {
                    mediaTask = await store.LoadAsync(mediaTask.Id).ConfigureAwait(false);
                }
                if (mediaTask.ProgressMax is > 0 && mediaTask.ProgressValue is not null)
                {
                    var fraction = Math.Clamp(
                        mediaTask.ProgressValue.Value / (double)mediaTask.ProgressMax.Value, 0, 1);
                    await context.ReportProgressAsync(
                        0.1 + (fraction * 0.8), ct: cancellationToken).ConfigureAwait(false);
                }
            }

            if (mediaTask.Status == MediaTaskStatus.Error)
                throw new InvalidOperationException("The media provider failed to generate the requested asset.");
            cancellationToken.ThrowIfCancellationRequested();
            var outputs = await provider.DownloadAsync(mediaTask, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (outputs is null || outputs.Count == 0)
                throw new InvalidOperationException("The media provider returned no output assets.");
            foreach (var output in outputs)
            {
                var absolute = WorkspacePaths.ResolveWithinNoReparsePoints(files.RootDirectory, output);
                if (!File.Exists(absolute))
                    throw new InvalidOperationException("A media provider output was not saved in the project workspace.");
            }

            mediaTask.OutputPaths = outputs.ToList();
            mediaTask.Workflow = request.WorkflowId;
            using (await context.AcquireMutationLeaseAsync(cancellationToken).ConfigureAwait(false))
            {
                await store.SaveAsync(mediaTask).ConfigureAwait(false);
            }
            if (provider is IMediaProviderListener listener)
                await listener.WaitForCompletionAsync(mediaTask, CancellationToken.None).ConfigureAwait(false);
            var result = new ExternalTaskResult
            {
                Output = JsonSerializer.Serialize(outputs),
                MediaTaskId = mediaTask.Id,
            };
            context.RegisterCancellationFinalizer(
                _ => CompensateCanceledGenerationAsync(context, provider, store, mediaTask));
            completed = true;
            return result;
        }
        finally
        {
            if (!completed)
            {
                try
                {
                    if (provider is IMediaProviderListener listener && mediaTask is not null)
                        await listener.WaitForCompletionAsync(mediaTask, CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    if (store is not null && mediaTask is not null)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            await CompensateCanceledGenerationAsync(context, provider!, store, mediaTask)
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            await CompensateFailedGenerationAsync(context, store, mediaTask).ConfigureAwait(false);
                        }
                    }
                }
            }
        }
    }

    private static async Task CompensateCanceledGenerationAsync(
        ExternalTaskExecutionContext context,
        IMediaProvider provider,
        MediaTaskStore store,
        MediaTask task)
    {
        var remoteCancellation = "failed";
        if (provider is IMediaProviderCancellation cancellation)
        {
            try
            {
                using var timeout = new CancellationTokenSource(RemoteCancellationTimeout);
                var result = await cancellation.CancelAsync(task, timeout.Token)
                    .WaitAsync(RemoteCancellationTimeout, CancellationToken.None).ConfigureAwait(false);
                remoteCancellation = result == ComfyUiCancellationResult.Confirmed
                    ? "confirmed"
                    : "already_completed";
            }
            catch (Exception)
            {
                // Remote cancellation is best-effort; local compensation must still complete.
            }
        }

        task.Params["remoteCancellation"] = remoteCancellation;
        await CompensateFailedGenerationAsync(context, store, task).ConfigureAwait(false);
    }

    private static async Task CompensateFailedGenerationAsync(
        ExternalTaskExecutionContext context,
        MediaTaskStore store,
        MediaTask task)
    {
        using var lease = await context.AcquireCleanupMutationLeaseAsync(CancellationToken.None)
            .ConfigureAwait(false);
        var latest = await store.LoadAsync(task.Id).ConfigureAwait(false);
        var outputPaths = latest.OutputPaths.Concat(task.OutputPaths)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToArray();
        latest.Status = MediaTaskStatus.Error;
        latest.ErrorMessage = "Media generation did not complete.";
        latest.OutputPaths = [];
        if (task.Params.TryGetValue("remoteCancellation", out var remoteCancellation))
            latest.Params["remoteCancellation"] = remoteCancellation;
        await store.SaveAsync(latest).ConfigureAwait(false);
        task.Status = MediaTaskStatus.Error;
        task.ErrorMessage = latest.ErrorMessage;
        task.OutputPaths = [];
        foreach (var output in outputPaths)
        {
            WorkspacePaths.ResolveWithinNoReparsePoints(context.Files.RootDirectory, output);
            await context.Files.RemoveAsync(output, recursive: false, CancellationToken.None).ConfigureAwait(false);
        }
        await context.Files.RemoveAsync(
            $"assets/.staging/{task.Id}", recursive: true, CancellationToken.None).ConfigureAwait(false);
        try
        {
            await context.Files.RemoveAsync(
                "assets/.staging", recursive: false, CancellationToken.None).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Another task owns remaining staged outputs.
        }
    }

    private void ValidateProviderConfiguration()
    {
        if (string.IsNullOrWhiteSpace(_settings.ComfyUiUrl))
            throw new ArgumentException("The media provider is not configured.");
    }

    private static string ResolveWorkflowId(string kind, string workflowId, bool hasInput) =>
        (kind, workflowId?.ToLowerInvariant(), hasInput) switch
        {
            ("image", "text2img", false) => "text2img",
            ("image", "img2img", true) => "img2img",
            ("video", "text2video", false) => "text2video",
            ("video", "img2video", true) => "img2video",
            _ => throw new ArgumentException(
                "Workflow id must match the media kind and whether an input image is supplied.",
                nameof(workflowId)),
        };

    private static void ValidateBuiltInWorkflowAbsent(IWorkspaceFiles files, string workflowId)
    {
        var path = WorkspacePaths.ResolveWithinNoReparsePoints(
            files.RootDirectory, $"assets/workflows/{workflowId}.json");
        if (File.Exists(path) || Directory.Exists(path))
        {
            throw new ArgumentException(
                "External generation cannot use project-supplied workflow files.",
                nameof(files));
        }
    }

    private static string ValidateInputAsset(IWorkspaceFiles files, string inputAssetPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputAssetPath);
        var absolute = WorkspacePaths.ResolveWithinNoReparsePoints(files.RootDirectory, inputAssetPath);
        if (!File.Exists(absolute))
            throw new FileNotFoundException("The media input asset was not found.", inputAssetPath);
        if (!InputImageExtensions.Contains(Path.GetExtension(inputAssetPath)))
            throw new ArgumentException("The input asset must be a supported image.", nameof(inputAssetPath));
        return absolute;
    }
}
