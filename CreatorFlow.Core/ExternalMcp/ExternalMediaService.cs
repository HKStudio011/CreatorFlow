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

/// <summary>Runs bounded media generation through the configured media provider.</summary>
public sealed class ExternalMediaService
{
    private const string BuiltInWorkflowId = "text2img";
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly HttpClient ProviderHttpClient = new();
    private readonly AppSettings _settings;
    private readonly Func<IWorkspaceFiles, IMediaProvider> _providerFactory;

    /// <summary>Binds external generation to application-owned provider configuration.</summary>
    public ExternalMediaService(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        _providerFactory = files => new ComfyUiMediaProvider(
            new ComfyUiClient(ProviderHttpClient, _settings.ComfyUiUrl),
            new MediaTaskStore(files),
            files);
    }

    internal ExternalMediaService(
        AppSettings settings,
        Func<IWorkspaceFiles, IMediaProvider> providerFactory)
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
        if (!string.Equals(workflowId, BuiltInWorkflowId, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Workflow id is not an allowed built-in workflow.", nameof(workflowId));
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        ValidateBuiltInWorkflowAbsent(files);
        if (inputAssetPath is not null) ValidateInputAsset(files, inputAssetPath);
        return new ExternalMediaTaskPayload(
            canonicalKind, BuiltInWorkflowId, prompt.Trim(), inputAssetPath);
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
        JsonDocument workflow;
        using (await context.AcquireMutationLeaseAsync(cancellationToken).ConfigureAwait(false))
        {
            ValidateBuiltInWorkflowAbsent(files);
            if (request.InputAssetPath is not null) ValidateInputAsset(files, request.InputAssetPath);
            workflow = await WorkflowTemplates.LoadAsync(files, request.WorkflowId, request.Prompt)
                .ConfigureAwait(false);
        }

        var provider = _providerFactory(files)
            ?? throw new InvalidOperationException("The configured media provider is unavailable.");
        var type = (request.Kind, request.InputAssetPath is null) switch
        {
            ("image", true) => MediaTaskType.TextToImage,
            ("image", false) => MediaTaskType.ImageToImage,
            ("video", true) => MediaTaskType.TextToVideo,
            ("video", false) => MediaTaskType.ImageToVideo,
            _ => throw new ArgumentException("The media task kind is invalid.", nameof(payload)),
        };
        MediaTask mediaTask;
        using (workflow)
        {
            mediaTask = await provider.SubmitAsync(type, request.Prompt, workflow, cancellationToken)
                .ConfigureAwait(false);
        }

        mediaTask.Workflow = request.WorkflowId;
        if (request.InputAssetPath is not null)
            mediaTask.Params["inputAssetPath"] = request.InputAssetPath;
        var store = new MediaTaskStore(files);
        using (await context.AcquireMutationLeaseAsync(cancellationToken).ConfigureAwait(false))
        {
            await store.SaveAsync(mediaTask).ConfigureAwait(false);
        }
        await context.ReportProgressAsync(0.1, ct: cancellationToken).ConfigureAwait(false);

        while (mediaTask.Status is MediaTaskStatus.Pending or MediaTaskStatus.Running)
        {
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            mediaTask = await store.LoadAsync(mediaTask.Id).ConfigureAwait(false);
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

        return new ExternalTaskResult
        {
            Output = JsonSerializer.Serialize(outputs),
            MediaTaskId = mediaTask.Id,
        };
    }

    private void ValidateProviderConfiguration()
    {
        if (string.IsNullOrWhiteSpace(_settings.ComfyUiUrl))
            throw new ArgumentException("The media provider is not configured.");
    }

    private static void ValidateBuiltInWorkflowAbsent(IWorkspaceFiles files)
    {
        var path = WorkspacePaths.ResolveWithinNoReparsePoints(
            files.RootDirectory, $"assets/workflows/{BuiltInWorkflowId}.json");
        if (File.Exists(path) || Directory.Exists(path))
        {
            throw new ArgumentException(
                "External generation cannot use project-supplied workflow files.",
                nameof(files));
        }
    }

    private static void ValidateInputAsset(IWorkspaceFiles files, string inputAssetPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputAssetPath);
        var absolute = WorkspacePaths.ResolveWithinNoReparsePoints(files.RootDirectory, inputAssetPath);
        if (!File.Exists(absolute))
            throw new FileNotFoundException("The media input asset was not found.", inputAssetPath);
    }
}
