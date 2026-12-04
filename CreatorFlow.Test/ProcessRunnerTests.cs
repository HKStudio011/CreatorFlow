using System.Diagnostics;
using CreatorFlow.Core.Media;

namespace CreatorFlow.Test;

public class ProcessRunnerTests
{
    private static ProcessStartInfo CreateOutputProcess()
    {
        var startInfo = new ProcessStartInfo();
        if (OperatingSystem.IsWindows())
        {
            startInfo.FileName = "cmd.exe";
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add("echo standard output&&echo standard error 1>&2&&exit 7");
        }
        else
        {
            startInfo.FileName = "/bin/sh";
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add("printf 'standard output\\n'; printf 'standard error\\n' >&2; exit 7");
        }

        return startInfo;
    }

    private static ProcessStartInfo CreateLongRunningProcess()
    {
        var startInfo = new ProcessStartInfo();
        if (OperatingSystem.IsWindows())
        {
            startInfo.FileName = "cmd.exe";
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add("ping -n 30 127.0.0.1 >nul");
        }
        else
        {
            startInfo.FileName = "/bin/sh";
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add("sleep 30");
        }

        return startInfo;
    }

    [Fact]
    public async Task RunAsync_ProcessExits_CapturesExitCodeAndBothStreams()
    {
        var runner = new ProcessRunner();
        var startInfo = CreateOutputProcess();

        var result = await runner.RunAsync(startInfo, CancellationToken.None);

        Assert.Equal(7, result.ExitCode);
        Assert.Equal("standard output", result.StandardOutput.Trim());
        Assert.Equal("standard error", result.StandardError.Trim());
        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.RedirectStandardOutput);
        Assert.True(startInfo.RedirectStandardError);
    }

    [Fact]
    public async Task RunAsync_CancellationRequested_StopsWaitingAndThrows()
    {
        var runner = new ProcessRunner();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runner.RunAsync(CreateLongRunningProcess(), cancellation.Token));
    }
}
