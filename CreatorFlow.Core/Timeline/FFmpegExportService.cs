using System.Diagnostics;
using System.Globalization;
using System.Text;
using CreatorFlow.Core.Media;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Timeline;

/// <summary>
/// Normalizes timeline clips to a common H.264 profile, concatenates them in
/// track order, and optionally muxes background audio into a completed MP4.
/// </summary>
public sealed class FFmpegExportService
{
    private const string VideoFilter =
        "scale=1920:1080:force_original_aspect_ratio=decrease," +
        "pad=1920:1080:(ow-iw)/2:(oh-ih)/2:black,fps=24,format=yuv420p";

    private readonly IWorkspaceFiles _files;
    private readonly IMediaProbe _probe;
    private readonly IProcessRunner _runner;
    private readonly string _ffmpegPath;

    /// <summary>Binds export to a project workspace, media probe, and process runner.</summary>
    public FFmpegExportService(
        IWorkspaceFiles files, IMediaProbe probe, IProcessRunner runner, string ffmpegPath)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);
        _files = files;
        _probe = probe;
        _runner = runner;
        _ffmpegPath = ffmpegPath;
    }

    /// <summary>
    /// Exports the video track to a new workspace-relative MP4 path. Video durations
    /// are probed again before encoding. Failures are reported through
    /// <paramref name="progress"/> and rethrown; no partial file is published as output.
    /// </summary>
    public async Task<ExportResult> ExportAsync(
        TimelineDocument document,
        IProgress<ExportTask>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var task = new ExportTask();
        var log = new StringBuilder();
        string? workRelative = null;

        try
        {
            ct.ThrowIfCancellationRequested();
            task.Status = "running";
            Report(progress, task);

            var preparation = await PrepareAsync(document, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            await _files.MkdirAsync("exports", ct).ConfigureAwait(false);
            await _files.MkdirAsync("exports/.work", ct).ConfigureAwait(false);
            workRelative = $"exports/.work/{task.Id}";
            await _files.MkdirAsync(workRelative, ct).ConfigureAwait(false);
            var workAbsolute = ResolveWorkspacePath(workRelative);
            var outputRelative = ChooseOutputPath();

            for (var index = 0; index < preparation.Clips.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var clip = preparation.Clips[index];
                task.CurrentClip = clip.Source.AssetPath;
                task.Progress = index / (double)preparation.Clips.Count;

                var segmentPath = Path.Combine(workAbsolute, $"segment-{index:D4}.mp4");
                var arguments = CreateNormalizeArguments(clip, segmentPath);
                await RunFFmpegAsync(arguments, workAbsolute, workRelative, log, ct).ConfigureAwait(false);

                task.Progress = (index + 1) / (double)preparation.Clips.Count;
                Report(progress, task);
            }

            var concatRelative = $"{workRelative}/concat.txt";
            var concatAbsolute = Path.Combine(workAbsolute, "concat.txt");
            var concatContent = string.Concat(
                preparation.Clips.Select((_, index) => $"file 'segment-{index:D4}.mp4'\n"));
            await _files.WriteAsync(concatRelative, concatContent, exclusive: true, ct).ConfigureAwait(false);

            var joinedRelative = $"{workRelative}/joined.mp4";
            var joinedAbsolute = Path.Combine(workAbsolute, "joined.mp4");
            await RunFFmpegAsync(
                ["-n", "-f", "concat", "-safe", "0", "-i", concatAbsolute,
                    "-c", "copy", joinedAbsolute],
                workAbsolute, workRelative, log, ct).ConfigureAwait(false);

            var completedRelative = joinedRelative;
            if (preparation.AudioPath is not null)
            {
                completedRelative = $"{workRelative}/muxed.mp4";
                var muxedAbsolute = Path.Combine(workAbsolute, "muxed.mp4");
                await RunFFmpegAsync(
                    ["-n", "-i", joinedAbsolute, "-i", preparation.AudioPath,
                        "-af", "apad", "-c:v", "copy", "-c:a", "aac",
                        "-ar", "48000", "-ac", "2", "-t", FormatSeconds(preparation.TotalDuration),
                        "-movflags", "+faststart", muxedAbsolute],
                    workAbsolute, workRelative, log, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            await _files.RenameAsync(completedRelative, outputRelative, ct).ConfigureAwait(false);
            await TryCleanupWorkAsync(workRelative).ConfigureAwait(false);

            task.Status = "done";
            task.CurrentClip = null;
            task.Progress = 1;
            task.OutputPath = outputRelative;
            Report(progress, task);
            return new ExportResult { OutputPath = outputRelative };
        }
        catch (Exception error)
        {
            task.Status = "error";
            task.OutputPath = null;
            task.ErrorMessage = error is OperationCanceledException && ct.IsCancellationRequested
                ? "Export was canceled."
                : error.Message;
            log.AppendLine(task.ErrorMessage);
            if (workRelative is not null)
                await TryWriteLogAsync(workRelative, log).ConfigureAwait(false);
            Report(progress, task);
            throw;
        }
    }

    private async Task<Preparation> PrepareAsync(TimelineDocument document, CancellationToken ct)
    {
        var ordered = document.VideoClips.OrderBy(clip => clip.Order).ToList();
        if (ordered.Count == 0)
            throw new InvalidOperationException("Cannot export an empty timeline.");

        var clips = new List<PreparedClip>(ordered.Count);
        foreach (var clip in ordered)
        {
            ct.ThrowIfCancellationRequested();
            var kind = MediaAssetTypes.GetKind(clip.AssetPath);
            if (kind is not MediaAssetKind.Image and not MediaAssetKind.Video)
            {
                throw new InvalidOperationException(
                    $"Unsupported video-track asset: '{clip.AssetPath}'.");
            }

            var absolutePath = ResolveExistingAsset(clip.AssetPath);
            if (kind == MediaAssetKind.Image
                && (!double.IsFinite(clip.Duration) || clip.Duration < 0.1 || clip.Duration > 60))
            {
                throw new InvalidOperationException(
                    $"Image duration for '{clip.AssetPath}' must be between 0.1 and 60 seconds.");
            }

            clips.Add(new PreparedClip(clip, kind, absolutePath, clip.Duration));
        }

        string? audioPath = null;
        if (document.AudioClip is not null)
        {
            if (MediaAssetTypes.GetKind(document.AudioClip.AssetPath) != MediaAssetKind.Audio)
            {
                throw new InvalidOperationException(
                    $"Unsupported background-audio asset: '{document.AudioClip.AssetPath}'.");
            }
            audioPath = ResolveExistingAsset(document.AudioClip.AssetPath);
        }

        foreach (var clip in clips.Where(clip => clip.Kind == MediaAssetKind.Video))
        {
            var duration = await _probe.GetDurationAsync(clip.AbsolutePath, ct).ConfigureAwait(false);
            if (!double.IsFinite(duration) || duration <= 0)
            {
                throw new InvalidOperationException(
                    $"Video duration for '{clip.Source.AssetPath}' must be positive and finite.");
            }
            clip.Duration = duration;
        }

        ct.ThrowIfCancellationRequested();
        var totalDuration = clips.Sum(clip => clip.Duration);
        if (!double.IsFinite(totalDuration) || totalDuration <= 0)
            throw new InvalidOperationException("Timeline duration must be positive and finite.");

        foreach (var clip in clips)
            clip.Source.Duration = clip.Duration;
        document.VideoClips.Clear();
        document.VideoClips.AddRange(ordered);
        new TimelineStore(_files).RecalculateStarts(document);
        return new Preparation(clips, audioPath, totalDuration);
    }

    private static List<string> CreateNormalizeArguments(PreparedClip clip, string segmentPath)
    {
        var arguments = new List<string> { "-n" };
        if (clip.Kind == MediaAssetKind.Image)
            arguments.AddRange(["-loop", "1"]);
        arguments.AddRange(
            ["-i", clip.AbsolutePath, "-t", FormatSeconds(clip.Duration),
                "-vf", VideoFilter, "-an", "-c:v", "libx264",
                "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p",
                "-r", "24", segmentPath]);
        return arguments;
    }

    private async Task RunFFmpegAsync(
        IEnumerable<string> arguments,
        string workAbsolute,
        string workRelative,
        StringBuilder log,
        CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo(_ffmpegPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workAbsolute,
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        log.AppendLine($"$ {_ffmpegPath} {string.Join(' ', startInfo.ArgumentList)}");
        var result = await _runner.RunAsync(startInfo, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(result.StandardOutput))
            log.AppendLine(result.StandardOutput.TrimEnd());
        if (!string.IsNullOrWhiteSpace(result.StandardError))
            log.AppendLine(result.StandardError.TrimEnd());
        log.AppendLine($"exit={result.ExitCode}");
        await TryWriteLogAsync(workRelative, log).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(result.StandardError)
                ? ""
                : $": {result.StandardError.Trim()}";
            throw new InvalidOperationException(
                $"FFmpeg exited with code {result.ExitCode}{detail}");
        }
    }

    private string ResolveExistingAsset(string assetPath)
    {
        var absolutePath = ResolveWorkspacePath(assetPath);
        if (!File.Exists(absolutePath))
            throw new FileNotFoundException($"Timeline asset not found: '{assetPath}'.", assetPath);
        return absolutePath;
    }

    private string ResolveWorkspacePath(string relativePath)
    {
        var fullPath = WorkspacePaths.ResolveWithin(_files.RootDirectory, relativePath);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var current = fullPath;
        while (!current.Equals(_files.RootDirectory, comparison))
        {
            if ((File.Exists(current) || Directory.Exists(current))
                && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new ArgumentException(
                    $"Reparse points are not allowed in export paths: '{relativePath}'.",
                    nameof(relativePath));
            }

            var parent = Path.GetDirectoryName(current);
            if (parent is null || parent.Length < _files.RootDirectory.Length)
                break;
            current = parent;
        }
        return fullPath;
    }

    private string ChooseOutputPath()
    {
        var timestamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        for (var suffix = 0; ; suffix++)
        {
            var fileName = suffix == 0 ? $"{timestamp}.mp4" : $"{timestamp}-{suffix}.mp4";
            var relativePath = $"exports/{fileName}";
            var absolutePath = ResolveWorkspacePath(relativePath);
            if (!File.Exists(absolutePath) && !Directory.Exists(absolutePath))
                return relativePath;
        }
    }

    private async Task TryWriteLogAsync(string workRelative, StringBuilder log)
    {
        try
        {
            await _files.WriteAsync(
                $"{workRelative}/export.log", log.ToString(), exclusive: false,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Preserve the export result or original process error if diagnostic logging fails.
        }
    }

    private async Task TryCleanupWorkAsync(string workRelative)
    {
        try
        {
            await _files.RemoveAsync(workRelative, recursive: true, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A completed output remains valid if temporary-file cleanup is delayed.
        }
    }

    private static string FormatSeconds(double value) =>
        value.ToString("0.###############", CultureInfo.InvariantCulture);

    private static void Report(IProgress<ExportTask>? progress, ExportTask task)
    {
        progress?.Report(new ExportTask
        {
            Id = task.Id,
            Status = task.Status,
            CurrentClip = task.CurrentClip,
            Progress = task.Progress,
            OutputPath = task.OutputPath,
            ErrorMessage = task.ErrorMessage,
        });
    }

    private sealed class PreparedClip(
        TimelineClip source, MediaAssetKind kind, string absolutePath, double duration)
    {
        public TimelineClip Source { get; } = source;
        public MediaAssetKind Kind { get; } = kind;
        public string AbsolutePath { get; } = absolutePath;
        public double Duration { get; set; } = duration;
    }

    private sealed record Preparation(
        IReadOnlyList<PreparedClip> Clips, string? AudioPath, double TotalDuration);
}
