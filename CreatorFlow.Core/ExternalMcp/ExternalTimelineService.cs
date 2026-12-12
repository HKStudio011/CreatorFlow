using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Media;
using CreatorFlow.Core.Timeline;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.ExternalMcp;

/// <summary>Mutates saved timelines and runs their bounded MP4 exports.</summary>
public sealed class ExternalTimelineService
{
    private readonly AppSettings _settings;
    private readonly AutomationManager _automationManager;
    private readonly Func<IWorkspaceFiles, IMediaProbe> _probeFactory;
    private readonly IProcessRunner _runner;

    /// <summary>Binds timeline work to application-owned process configuration and the shared lease.</summary>
    public ExternalTimelineService(AppSettings settings, AutomationManager automationManager)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(automationManager);
        _settings = settings;
        _automationManager = automationManager;
        _runner = new ProcessRunner();
        _probeFactory = _ => new FfprobeMediaProbe(_runner, _settings.FFprobePath);
    }

    internal ExternalTimelineService(
        AppSettings settings,
        AutomationManager automationManager,
        Func<IWorkspaceFiles, IMediaProbe> probeFactory,
        IProcessRunner runner)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(automationManager);
        ArgumentNullException.ThrowIfNull(probeFactory);
        ArgumentNullException.ThrowIfNull(runner);
        _settings = settings;
        _automationManager = automationManager;
        _probeFactory = probeFactory;
        _runner = runner;
    }

    /// <summary>Adds one existing image or probed-duration video to the saved video track.</summary>
    public async Task<TimelineDocument> AddAssetAsync(
        IWorkspaceFiles files,
        string assetPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ValidateAsset(files, assetPath, MediaAssetKind.Image, MediaAssetKind.Video);
        if (MediaAssetTypes.GetKind(assetPath) == MediaAssetKind.Video
            && string.IsNullOrWhiteSpace(_settings.FFprobePath))
        {
            throw new ArgumentException("The media probe is not configured.");
        }

        var store = new TimelineStore(files);
        var editor = new TimelineEditor(store, _probeFactory(files));
        var preparation = await editor.PrepareAssetAsync(assetPath, cancellationToken).ConfigureAwait(false);
        using var lease = await _automationManager.AcquireAgentRunLockAsync(cancellationToken)
            .ConfigureAwait(false);
        ValidateAsset(files, assetPath, MediaAssetKind.Image, MediaAssetKind.Video);
        var document = await store.LoadAsync().ConfigureAwait(false);
        editor.CommitAsset(document, preparation);
        await store.SaveAsync(document).ConfigureAwait(false);
        return document;
    }

    /// <summary>Replaces the saved timeline's background audio.</summary>
    public async Task<TimelineDocument> SetAudioAsync(
        IWorkspaceFiles files,
        string assetPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ValidateAsset(files, assetPath, MediaAssetKind.Audio);
        using var lease = await _automationManager.AcquireAgentRunLockAsync(cancellationToken)
            .ConfigureAwait(false);
        ValidateAsset(files, assetPath, MediaAssetKind.Audio);
        var store = new TimelineStore(files);
        var document = await store.LoadAsync().ConfigureAwait(false);
        store.SetAudio(document, assetPath);
        await store.SaveAsync(document).ConfigureAwait(false);
        return document;
    }

    /// <summary>Validates application-owned export configuration before task admission.</summary>
    public void ValidateExportConfiguration()
    {
        if (string.IsNullOrWhiteSpace(_settings.FFmpegPath))
            throw new ArgumentException("FFmpeg is not configured.");
        if (string.IsNullOrWhiteSpace(_settings.FFprobePath))
            throw new ArgumentException("The media probe is not configured.");
    }

    /// <summary>Exports one saved timeline through the existing FFmpeg service.</summary>
    public async Task<ExternalTaskResult> RunAsync(
        ExternalTask task,
        object? payload,
        ExternalTaskExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(context);
        if (task.Type != ExternalTaskType.TimelineExport || payload is not null)
            throw new ArgumentException("The external task payload does not match its category.", nameof(payload));
        ValidateExportConfiguration();
        cancellationToken.ThrowIfCancellationRequested();
        var files = context.Files;
        TimelineDocument document;
        using (await context.AcquireMutationLeaseAsync(cancellationToken).ConfigureAwait(false))
        {
            document = await new TimelineStore(files).LoadAsync().ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var exporter = new FFmpegExportService(
            files, _probeFactory(files), _runner, _settings.FFmpegPath);
        var result = await exporter.ExportAsync(
            document,
            new ExternalExportProgress(context, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var outputAbsolute = WorkspacePaths.ResolveWithinNoReparsePoints(
            files.RootDirectory, result.OutputPath);
        if (!File.Exists(outputAbsolute))
            throw new InvalidOperationException("The completed MP4 was not saved in the project workspace.");
        var externalResult = new ExternalTaskResult
        {
            Output = result.OutputPath,
            ExportPath = result.OutputPath,
        };
        context.RegisterCancellationFinalizer(
            _ => CompensateCompletedExportAsync(context, files, result.OutputPath));
        return externalResult;
    }

    private static async Task CompensateCompletedExportAsync(
        ExternalTaskExecutionContext context,
        IWorkspaceFiles files,
        string outputPath)
    {
        using var lease = await context.AcquireCleanupMutationLeaseAsync(CancellationToken.None)
            .ConfigureAwait(false);
        WorkspacePaths.ResolveWithinNoReparsePoints(files.RootDirectory, outputPath);
        await files.RemoveAsync(outputPath, recursive: false, CancellationToken.None).ConfigureAwait(false);
    }

    private static void ValidateAsset(
        IWorkspaceFiles files,
        string assetPath,
        params MediaAssetKind[] allowedKinds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetPath);
        var absolute = WorkspacePaths.ResolveWithinNoReparsePoints(files.RootDirectory, assetPath);
        if (!File.Exists(absolute))
            throw new FileNotFoundException("The timeline asset was not found.", assetPath);
        var kind = MediaAssetTypes.GetKind(assetPath);
        if (!allowedKinds.Contains(kind))
            throw new ArgumentException("The asset kind is not supported by this timeline tool.", nameof(assetPath));
    }

    private sealed class ExternalExportProgress(
        ExternalTaskExecutionContext context,
        CancellationToken cancellationToken) : IProgress<ExportTask>
    {
        public void Report(ExportTask value)
        {
            if (value.Status != "running") return;
            try
            {
                context.ReportProgressAsync(
                    Math.Clamp(value.Progress, 0, 0.99), ct: cancellationToken)
                    .GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // FFmpegExportService observes the same token and performs its normal cancellation cleanup.
            }
        }
    }
}
