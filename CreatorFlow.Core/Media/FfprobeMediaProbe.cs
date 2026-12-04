using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace CreatorFlow.Core.Media;

/// <summary>Reads media duration by invoking an FFprobe executable.</summary>
public sealed class FfprobeMediaProbe : IMediaProbe
{
    private readonly IProcessRunner _runner;
    private readonly string _ffprobePath;

    /// <summary>Creates a probe using the supplied process runner and FFprobe executable.</summary>
    public FfprobeMediaProbe(IProcessRunner runner, string ffprobePath)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentException.ThrowIfNullOrWhiteSpace(ffprobePath);
        _runner = runner;
        _ffprobePath = ffprobePath;
    }

    /// <inheritdoc />
    public async Task<double> GetDurationAsync(
        string absolutePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(absolutePath);

        var startInfo = new ProcessStartInfo
        {
            FileName = _ffprobePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-show_entries");
        startInfo.ArgumentList.Add("format=duration");
        startInfo.ArgumentList.Add("-of");
        startInfo.ArgumentList.Add("json");
        startInfo.ArgumentList.Add(absolutePath);

        var result = await _runner.RunAsync(startInfo, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            var error = string.IsNullOrWhiteSpace(result.StandardError)
                ? "No error output."
                : result.StandardError.Trim();
            throw new InvalidOperationException(
                $"ffprobe failed with exit code {result.ExitCode}: {error}");
        }

        try
        {
            using var document = JsonDocument.Parse(result.StandardOutput);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("format", out var format)
                && format.ValueKind == JsonValueKind.Object
                && format.TryGetProperty("duration", out var durationElement)
                && durationElement.ValueKind == JsonValueKind.String
                && double.TryParse(
                    durationElement.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var duration)
                && double.IsFinite(duration)
                && duration > 0)
            {
                return duration;
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("ffprobe returned invalid JSON.", ex);
        }

        throw new InvalidOperationException("ffprobe did not return a positive, finite duration.");
    }
}
