using System.Diagnostics;
using System.Globalization;
using CreatorFlow.Core.Media;

namespace CreatorFlow.Test;

public class FfprobeMediaProbeTests
{
    private sealed class FakeRunner : IProcessRunner
    {
        private readonly ProcessResult _result;

        public FakeRunner(ProcessResult result) => _result = result;

        public ProcessStartInfo? StartInfo { get; private set; }

        public Task<ProcessResult> RunAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken = default)
        {
            StartInfo = startInfo;
            return Task.FromResult(_result);
        }
    }

    private static (FfprobeMediaProbe Probe, FakeRunner Runner) Create(ProcessResult result)
    {
        var runner = new FakeRunner(result);
        return (new FfprobeMediaProbe(runner, "ffprobe-custom"), runner);
    }

    [Fact]
    public async Task GetDurationAsync_ValidJson_ReturnsDurationAndUsesExpectedArguments()
    {
        var (probe, runner) = Create(new ProcessResult
        {
            ExitCode = 0,
            StandardOutput = "{\"format\":{\"duration\":\"5.25\"}}",
            StandardError = "",
        });
        var mediaPath = Path.Combine(Path.GetTempPath(), "media with spaces.mp4");

        var duration = await probe.GetDurationAsync(mediaPath, CancellationToken.None);

        Assert.Equal(5.25, duration);
        Assert.NotNull(runner.StartInfo);
        Assert.Equal("ffprobe-custom", runner.StartInfo.FileName);
        Assert.Equal(
            ["-v", "error", "-show_entries", "format=duration", "-of", "json", mediaPath],
            runner.StartInfo.ArgumentList.ToArray());
        Assert.False(runner.StartInfo.UseShellExecute);
        Assert.True(runner.StartInfo.RedirectStandardOutput);
        Assert.True(runner.StartInfo.RedirectStandardError);
    }

    [Fact]
    public async Task GetDurationAsync_CommaDecimalCulture_StillParsesInvariantJsonNumber()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("fr-FR");
            var (probe, _) = Create(new ProcessResult
            {
                ExitCode = 0,
                StandardOutput = "{\"format\":{\"duration\":\"5.25\"}}",
                StandardError = "",
            });

            var duration = await probe.GetDurationAsync("media.mp4", CancellationToken.None);

            Assert.Equal(5.25, duration);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public async Task GetDurationAsync_NonzeroExit_ThrowsWithFfprobeError()
    {
        var (probe, _) = Create(new ProcessResult
        {
            ExitCode = 17,
            StandardOutput = "",
            StandardError = "bad media",
        });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => probe.GetDurationAsync("media.mp4", CancellationToken.None));

        Assert.Contains("17", ex.Message);
        Assert.Contains("bad media", ex.Message);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public async Task GetDurationAsync_NonPositiveOrNonFiniteDuration_Throws(string duration)
    {
        var (probe, _) = Create(new ProcessResult
        {
            ExitCode = 0,
            StandardOutput = $"{{\"format\":{{\"duration\":\"{duration}\"}}}}",
            StandardError = "",
        });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => probe.GetDurationAsync("media.mp4", CancellationToken.None));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"format\":{}}")]
    [InlineData("{\"format\":{\"duration\":\"N/A\"}}")]
    public async Task GetDurationAsync_MissingOrMalformedDuration_Throws(string output)
    {
        var (probe, _) = Create(new ProcessResult
        {
            ExitCode = 0,
            StandardOutput = output,
            StandardError = "",
        });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => probe.GetDurationAsync("media.mp4", CancellationToken.None));
    }
}
