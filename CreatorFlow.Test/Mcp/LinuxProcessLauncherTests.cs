using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Mcp.Processes;
using ModelContextProtocol.Client;

namespace CreatorFlow.Test.Mcp;

public class LinuxProcessLauncherTests
{
    [Fact]
    public void CreateStartInfo_DirectCommandAndMetacharacters_ArePreservedAsDistinctArguments()
    {
        var options = CreateOptions();
        options.Command = "/tmp/server path/mcp;$(id)";
        options.Arguments =
        [
            "plain",
            "space separated",
            "; touch /tmp/not-run",
            "$(id)",
            "quote\"'\\line\nnext",
            "",
            "--pdeathsig",
        ];
        options.WorkingDirectory = "/tmp/work tree";

        var startInfo = LinuxProcessLauncher.CreateStartInfo(options);

        Assert.Equal("setsid", startInfo.FileName);
        Assert.Equal(
            [
                "setpriv",
                "--pdeathsig",
                "SIGKILL",
                "--",
                "/tmp/server path/mcp;$(id)",
                "plain",
                "space separated",
                "; touch /tmp/not-run",
                "$(id)",
                "quote\"'\\line\nnext",
                "",
                "--pdeathsig",
            ],
            startInfo.ArgumentList);
        Assert.Equal("", startInfo.Arguments);
        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.CreateNoWindow);
        Assert.True(startInfo.RedirectStandardInput);
        Assert.True(startInfo.RedirectStandardOutput);
        Assert.True(startInfo.RedirectStandardError);
        Assert.Equal("/tmp/work tree", startInfo.WorkingDirectory);
        Assert.Equal(Encoding.UTF8.CodePage, startInfo.StandardInputEncoding!.CodePage);
        Assert.Equal(Encoding.UTF8.CodePage, startInfo.StandardOutputEncoding!.CodePage);
        Assert.Equal(Encoding.UTF8.CodePage, startInfo.StandardErrorEncoding!.CodePage);
    }

    [Fact]
    public void CreateStartInfo_CuratedEnvironment_DoesNotLeakHostVariables()
    {
        var options = CreateOptions();
        options.EnvironmentVariables = new Dictionary<string, string?>
        {
            ["PATH"] = "/custom/bin",
            ["CREATORFLOW_TEST"] = "exact value",
            ["REMOVED"] = null,
        };

        var startInfo = LinuxProcessLauncher.CreateStartInfo(options);

        Assert.Equal(2, startInfo.Environment.Count);
        Assert.Equal("/custom/bin", startInfo.Environment["PATH"]);
        Assert.Equal("exact value", startInfo.Environment["CREATORFLOW_TEST"]);
        Assert.False(startInfo.Environment.ContainsKey("REMOVED"));
    }

    [Theory]
    [InlineData("setsid")]
    [InlineData("setpriv")]
    [InlineData("--pdeathsig")]
    public void CreateLinux_MissingPrerequisite_FailsFastWithUtilLinuxGuidance(string missing)
    {
        var probe = new FakeProbe(missing switch
        {
            "setsid" => new LinuxPrerequisitesProbeResult(false, true, true),
            "setpriv" => new LinuxPrerequisitesProbeResult(true, false, false),
            _ => new LinuxPrerequisitesProbeResult(true, true, false),
        });
        var launchCount = 0;

        var error = Assert.Throws<LinuxPrerequisitesException>(() => OwnedProcessFactory.CreateLinux(
            CreateOptions(),
            probe,
            _ =>
            {
                launchCount++;
                return null;
            }));

        Assert.Contains(missing, error.Message, StringComparison.Ordinal);
        Assert.Contains("util-linux", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("unmanaged", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, probe.CallCount);
        Assert.Equal(0, launchCount);
    }

    [Fact]
    public void CreateLinux_ProbeFailure_FailsFastWithUtilLinuxGuidance()
    {
        var probeFailure = new IOException("controlled probe failure");
        var probe = new FakeProbe(new LinuxPrerequisitesProbeResult(true, true, true))
        {
            Failure = probeFailure,
        };
        var launchCount = 0;

        var error = Assert.Throws<LinuxPrerequisitesException>(() => OwnedProcessFactory.CreateLinux(
            CreateOptions(),
            probe,
            _ =>
            {
                launchCount++;
                return null;
            }));

        Assert.Contains("probe", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("util-linux", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Same(probeFailure, error.InnerException);
        Assert.Equal(0, launchCount);
    }

    [Fact]
    public void CreateLinux_LaunchFailure_FailsFastWithoutUnmanagedFallback()
    {
        var launchFailure = new Win32Exception("controlled launch failure");

        var error = Assert.Throws<LinuxPrerequisitesException>(() => OwnedProcessFactory.CreateLinux(
            CreateOptions(),
            new FakeProbe(new LinuxPrerequisitesProbeResult(true, true, true)),
            _ => throw launchFailure));

        Assert.Contains("launch", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("util-linux", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("unmanaged", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Same(launchFailure, error.InnerException);
    }

    [Fact]
    public void CreateLinux_NoProcessReturned_FailsFastWithoutUnmanagedFallback()
    {
        var error = Assert.Throws<LinuxPrerequisitesException>(() => OwnedProcessFactory.CreateLinux(
            CreateOptions(),
            new FakeProbe(new LinuxPrerequisitesProbeResult(true, true, true)),
            _ => null));

        Assert.Contains("launch", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("util-linux", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<IOException>(error.InnerException);
    }

    [Fact]
    public void CreateLinux_ReusesOneDedicatedLongLivedSpawningThread()
    {
        var spawningThreads = new List<(int Id, bool IsBackground, bool IsThreadPool)>();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            Assert.Throws<LinuxPrerequisitesException>(() => OwnedProcessFactory.CreateLinux(
                CreateOptions(),
                new FakeProbe(new LinuxPrerequisitesProbeResult(true, true, true)),
                _ =>
                {
                    lock (spawningThreads)
                    {
                        spawningThreads.Add((
                            Environment.CurrentManagedThreadId,
                            Thread.CurrentThread.IsBackground,
                            Thread.CurrentThread.IsThreadPoolThread));
                    }
                    return null;
                }));
        }

        Assert.Equal(2, spawningThreads.Count);
        Assert.Equal(spawningThreads[0].Id, spawningThreads[1].Id);
        Assert.NotEqual(Environment.CurrentManagedThreadId, spawningThreads[0].Id);
        Assert.All(spawningThreads, thread =>
        {
            Assert.True(thread.IsBackground);
            Assert.False(thread.IsThreadPool);
        });
    }

    [Fact]
    public async Task Start_RealLinuxSleep_DirectRootOwnsSessionAndProcessGroup()
    {
        if (!OperatingSystem.IsLinux()) return;
        var options = CreateOptions();
        options.Command = "/bin/sleep";
        options.Arguments = ["30"];

        using var process = OwnedProcessFactory.Create(options);

        await WaitForProcessNameAsync(process.Id, "sleep", TestContext.Current.CancellationToken);
        var stat = ReadProcStat(process.Id);
        Assert.Equal(process.Id, stat.ProcessGroup);
        Assert.Equal(process.Id, stat.Session);

        process.KillTree();
        Assert.True(process.WaitForExit(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task KillTree_RealLinuxSimpleChildInSameProcessGroup_KillsBoth()
    {
        if (!OperatingSystem.IsLinux()) return;
        var options = CreateOptions();
        options.Command = "/bin/sh";
        options.Arguments = ["-c", "sleep 30 & echo $!; wait"];
        using var process = OwnedProcessFactory.Create(options);
        using var reader = new StreamReader(process.StandardOutput);
        var childLine = await reader.ReadLineAsync(TestContext.Current.CancellationToken)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var childId = int.Parse(Assert.IsType<string>(childLine));
        var childStat = ReadProcStat(childId);
        Assert.Equal(process.Id, childStat.ProcessGroup);

        process.KillTree();

        Assert.True(process.WaitForExit(TimeSpan.FromSeconds(5)));
        await AssertLinuxProcessExitedAsync(childId, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task HttpFactory_DoesNotInvokeLinuxStdioPrerequisites()
    {
        var expected = new IOException("stop after HTTP transport selection");
        var stdioFactoryCalls = 0;
        var factory = new SdkMcpClientSessionFactory(
            (transport, _) =>
            {
                Assert.IsType<HttpClientTransport>(transport);
                return Task.FromException<McpClient>(expected);
            },
            _ =>
            {
                stdioFactoryCalls++;
                throw new LinuxPrerequisitesException("Linux stdio probe must not run for HTTP.");
            });
        var server = new McpServerDefinition
        {
            Id = "remote-http",
            Name = "Remote HTTP",
            Enabled = true,
            Transport = McpTransportType.StreamableHttp,
            Url = "https://example.com/mcp",
        };

        var actual = await Assert.ThrowsAsync<IOException>(
            () => factory.ConnectAsync(server, TestContext.Current.CancellationToken));

        Assert.Same(expected, actual);
        Assert.Equal(0, stdioFactoryCalls);
    }

    private static async Task WaitForProcessNameAsync(
        int processId,
        string expectedName,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (File.ReadAllText($"/proc/{processId}/comm").Trim() != expectedName)
            await Task.Delay(20, timeout.Token);
    }

    private static (char State, int ProcessGroup, int Session) ReadProcStat(int processId)
    {
        var stat = File.ReadAllText($"/proc/{processId}/stat");
        var commandEnd = stat.LastIndexOf(')');
        Assert.True(commandEnd > 0);
        var fields = stat[(commandEnd + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return (fields[0][0], int.Parse(fields[2]), int.Parse(fields[3]));
    }

    private static async Task AssertLinuxProcessExitedAsync(int processId, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (File.Exists($"/proc/{processId}"))
        {
            try
            {
                if (ReadProcStat(processId).State == 'Z') return;
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                return;
            }
            await Task.Delay(50, timeout.Token);
        }
    }

    private static StdioClientTransportOptions CreateOptions() => new()
    {
        Name = "linux-test",
        Command = "/usr/bin/example",
        Arguments = ["serve"],
        WorkingDirectory = Path.GetTempPath(),
        InheritEnvironmentVariables = false,
        EnvironmentVariables = new Dictionary<string, string?>
        {
            ["PATH"] = "/usr/bin:/bin",
        },
    };

    private sealed class FakeProbe(LinuxPrerequisitesProbeResult result) : ILinuxPrerequisitesProbe
    {
        internal Exception? Failure { get; init; }

        internal int CallCount { get; private set; }

        public LinuxPrerequisitesProbeResult Probe()
        {
            CallCount++;
            if (Failure is not null) throw Failure;
            return result;
        }
    }
}
