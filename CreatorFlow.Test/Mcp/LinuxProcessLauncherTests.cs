using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateLinux_ProbeKillOrPostKillWaitFailure_PreservesCauseWithoutInfiniteWait(
        bool failKill)
    {
        var failure = new InvalidOperationException(failKill
            ? "controlled probe kill failure"
            : "controlled post-kill wait failure");
        var probeProcess = new ControlledProbeProcess
        {
            KillFailure = failKill ? failure : null,
            PostKillWaitFailure = failKill ? null : failure,
        };
        var probe = new LinuxProcessLauncher.SystemPrerequisitesProbe(
            new ControlledProbeProcessFactory(probeProcess),
            timeoutMilliseconds: 25);
        var launchCount = 0;

        var starting = Task.Run(() => OwnedProcessFactory.CreateLinux(
            CreateOptions(),
            probe,
            _ =>
            {
                launchCount++;
                return null;
            }));
        var error = await Assert.ThrowsAsync<LinuxPrerequisitesException>(
            () => starting.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));

        var probeError = Assert.IsType<IOException>(error.InnerException);
        Assert.Same(failure, probeError.InnerException);
        Assert.DoesNotContain(Timeout.Infinite, probeProcess.WaitTimeouts);
        Assert.Equal(1, probeProcess.KillCount);
        Assert.Equal(0, launchCount);
    }

    [Fact]
    public async Task CreateLinux_ProbeStdioDrainTimeout_IsBoundedAndSkipsLaunch()
    {
        var probeProcess = new ControlledProbeProcess
        {
            InitialWaitResult = true,
        };
        var probe = new LinuxProcessLauncher.SystemPrerequisitesProbe(
            new ControlledProbeProcessFactory(probeProcess),
            timeoutMilliseconds: 25);
        var launchCount = 0;
        var starting = Task.Run(() => OwnedProcessFactory.CreateLinux(
            CreateOptions(),
            probe,
            _ =>
            {
                launchCount++;
                return null;
            }));

        LinuxPrerequisitesException error;
        try
        {
            error = await Assert.ThrowsAsync<LinuxPrerequisitesException>(
                () => starting.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        }
        finally
        {
            probeProcess.ReleaseDrain();
            try { await starting.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None); }
            catch (Exception)
            {
                // RED cleanup observes the legacy path after releasing its drain gate; assertion stays primary.
            }
        }

        var probeError = Assert.IsType<IOException>(error.InnerException);
        Assert.IsType<TimeoutException>(probeError.InnerException);
        Assert.DoesNotContain(Timeout.Infinite, probeProcess.WaitTimeouts);
        Assert.Equal(0, probeProcess.KillCount);
        Assert.Equal(0, launchCount);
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
    public async Task DisposeAsync_RootExitsFirst_KillsSameGroupChildBeforeDisposed()
    {
        if (!OperatingSystem.IsLinux()) return;
        var ct = TestContext.Current.CancellationToken;
        var pidFile = Path.Combine(Path.GetTempPath(), "cf-linux-root-first-" + Guid.NewGuid().ToString("N") + ".pid");
        var options = CreateOptions();
        options.Command = "/bin/sh";
        options.Arguments = ["-c", "sleep 30 & echo $! > \"$1\"; cat >/dev/null", "sh", pidFile];
        options.ShutdownTimeout = TimeSpan.FromSeconds(10);
        IOwnedProcess? process = null;
        var childId = 0;
        var disposedWhileChildWasRunning = false;
        var transport = new DirectStdioClientTransport(options, started => process = started);
        transport.Disposed += _ =>
        {
            if (childId > 0) disposedWhileChildWasRunning = IsLinuxProcessRunning(childId);
        };

        try
        {
            _ = await transport.ConnectAsync(ct);
            Assert.NotNull(process);
            childId = await ReadLinuxPidFileAsync(pidFile, ct);
            Assert.Equal(process.Id, ReadProcStat(childId).ProcessGroup);
            Assert.True(IsLinuxProcessRunning(childId), $"Same-group child PID {childId} did not survive until cleanup.");

            await transport.DisposeAsync(ct);

            Assert.False(
                disposedWhileChildWasRunning,
                $"Cleanup published Disposed while same-group child PID {childId} was still running.");
            await AssertLinuxProcessExitedAsync(childId, ct);
        }
        finally
        {
            try { await transport.DisposeAsync(CancellationToken.None); }
            catch { }
            if (process is not null && childId > 0) CleanupOwnedLinuxGroup(process.Id, childId);
            if (File.Exists(pidFile)) File.Delete(pidFile);
        }
    }

    [Fact]
    public async Task HostDeath_WithoutManagedCleanup_DirectRootExitsBeforeFixtureCleanup()
    {
        if (!OperatingSystem.IsLinux()) return;
        var ct = TestContext.Current.CancellationToken;
        var stateDirectory = Path.Combine(Path.GetTempPath(), "cf-linux-host-death-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stateDirectory);
        var applicationPath = ResolveLinuxServerApplicationPath();
        var startInfo = new ProcessStartInfo
        {
            FileName = applicationPath,
            WorkingDirectory = Path.GetDirectoryName(applicationPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("--linux-ownership-monitor");
        startInfo.ArgumentList.Add(stateDirectory);
        using var monitor = new Process { StartInfo = startInfo };
        var monitorStarted = false;
        var hostId = 0;
        var rootId = 0;
        var controlId = 0;
        Task<string>? stderr = null;

        try
        {
            monitorStarted = monitor.Start();
            Assert.True(monitorStarted, "Could not start the real Linux ownership monitor.");
            stderr = monitor.StandardError.ReadToEndAsync(CancellationToken.None);
            var ready = await monitor.StandardOutput.ReadLineAsync(ct).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(15), ct);
            hostId = await ReadLinuxPidFileAsync(Path.Combine(stateDirectory, "host.pid"), ct);
            Assert.Equal($"MONITOR_READY {monitor.Id} {hostId}", ready);
            rootId = await ReadLinuxPidFileAsync(Path.Combine(stateDirectory, "owned-root.pid"), ct);
            controlId = await ReadLinuxPidFileAsync(Path.Combine(stateDirectory, "setsid-only-control.pid"), ct);
            await WaitForLinuxRootReadyAsync(stateDirectory, ct);
            var rootSelfId = await ReadLinuxPidFileAsync(Path.Combine(stateDirectory, "owned-root-self.pid"), ct);
            Assert.Equal(rootId, rootSelfId);
            var parentDeathSignal = int.Parse(await File.ReadAllTextAsync(
                Path.Combine(stateDirectory, "owned-root.pdeathsig"), ct));
            Assert.Equal(9, parentDeathSignal);
            await WaitForProcessNameAsync(controlId, "sleep", ct);
            Assert.Equal(rootId, ReadProcStat(rootId).ProcessGroup);
            Assert.Equal(controlId, ReadProcStat(controlId).ProcessGroup);
            Assert.True(IsLinuxProcessRunning(hostId), $"Helper host PID {hostId} was not alive before host death.");
            Assert.True(IsLinuxProcessRunning(rootId), $"Direct root PID {rootId} was not alive before host death.");
            Assert.True(IsLinuxProcessRunning(controlId), $"Setsid-only control PID {controlId} was not alive before host death.");

            Assert.Equal(0, kill(hostId, 9));

            var hostWait = await ReadLinuxWaitStatusAsync(Path.Combine(stateDirectory, "host.wait-status"), ct);
            Assert.Equal(hostId, hostWait.ProcessId);
            Assert.Equal(9, hostWait.Status & 0x7f);
            (int ProcessId, int Status) rootWait;
            try
            {
                rootWait = await ReadLinuxWaitStatusAsync(Path.Combine(stateDirectory, "owned-root.wait-status"), ct);
            }
            catch (OperationCanceledException error)
            {
                throw new InvalidOperationException(
                    $"Direct root PID {rootId} did not exit after helper host death. " +
                    $"running={IsLinuxProcessRunning(rootId)}, PR_GET_PDEATHSIG={parentDeathSignal}.",
                    error);
            }
            Assert.Equal(rootId, rootWait.ProcessId);
            Assert.Equal(9, rootWait.Status & 0x7f);
            await AssertLinuxProcessExitedAsync(rootId, ct);
            Assert.True(
                IsLinuxProcessRunning(controlId),
                $"Setsid-only control PID {controlId} also exited, so PR_SET_PDEATHSIG was not isolated as the root-death cause.");
        }
        finally
        {
            if (hostId > 0 && IsLinuxProcessRunning(hostId)) _ = kill(hostId, 9);
            if (monitorStarted)
            {
                try
                {
                    if (!monitor.HasExited) _ = kill(monitor.Id, 9);
                }
                catch (InvalidOperationException) { }
                try { await monitor.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); }
                catch { }
            }
            if (rootId > 0) CleanupOwnedLinuxGroup(rootId, rootId);
            if (controlId > 0) CleanupOwnedLinuxGroup(controlId, controlId);
            if (stderr is not null)
            {
                try { await stderr.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None); }
                catch { }
            }
            if (Directory.Exists(stateDirectory)) Directory.Delete(stateDirectory, recursive: true);
        }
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

    private static async Task WaitForLinuxRootReadyAsync(string stateDirectory, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var readyPath = Path.Combine(stateDirectory, "owned-root.ready");
        var errorPath = Path.Combine(stateDirectory, "owned-root.error");
        while (!File.Exists(readyPath))
        {
            if (File.Exists(errorPath))
                throw new InvalidOperationException(await File.ReadAllTextAsync(errorPath, timeout.Token));
            await Task.Delay(25, timeout.Token);
        }
    }

    private static async Task WaitForLinuxFileAsync(string path, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!File.Exists(path)) await Task.Delay(25, timeout.Token);
    }

    private static async Task<int> ReadLinuxPidFileAsync(string path, CancellationToken cancellationToken)
    {
        await WaitForLinuxFileAsync(path, cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            var text = await File.ReadAllTextAsync(path, timeout.Token);
            if (int.TryParse(text, out var processId) && processId > 0) return processId;
            await Task.Delay(25, timeout.Token);
        }
    }

    private static async Task<(int ProcessId, int Status)> ReadLinuxWaitStatusAsync(
        string path,
        CancellationToken cancellationToken)
    {
        await WaitForLinuxFileAsync(path, cancellationToken);
        var parts = (await File.ReadAllTextAsync(path, cancellationToken)).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, parts.Length);
        return (int.Parse(parts[0]), int.Parse(parts[1]));
    }

    private static bool IsLinuxProcessRunning(int processId)
    {
        try
        {
            return ReadProcStat(processId).State != 'Z';
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static void CleanupOwnedLinuxGroup(int rootId, int knownGroupMemberId)
    {
        try
        {
            if (ReadProcStat(knownGroupMemberId).ProcessGroup == rootId) _ = kill(-rootId, 9);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            // The owned process or group member already exited.
        }
    }

    private static string ResolveLinuxServerApplicationPath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        var configuration = directory.Parent?.Name ?? "Debug";
        for (var current = directory; current is not null; current = current.Parent)
        {
            if (!File.Exists(Path.Combine(current.FullName, "CreatorFlow.slnx"))) continue;
            var path = Path.Combine(
                current.FullName,
                "CreatorFlow.McpTestServer",
                "bin",
                configuration,
                "net10.0",
                "CreatorFlow.McpTestServer");
            return File.Exists(path) ? path : throw new FileNotFoundException("The Linux ownership host apphost was not built.", path);
        }
        throw new DirectoryNotFoundException("Could not locate the repository root from the test output directory.");
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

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

    private sealed class ControlledProbeProcessFactory(ControlledProbeProcess process) : ILinuxProbeProcessFactory
    {
        private int _createCount;

        public ILinuxProbeProcess Create(ProcessStartInfo startInfo)
        {
            if (Interlocked.Increment(ref _createCount) != 1)
                throw new InvalidOperationException("Unexpected additional probe process.");
            return process;
        }
    }

    private sealed class ControlledProbeProcess : ILinuxProbeProcess
    {
        private readonly TaskCompletionSource<string> _standardOutput =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<string> _standardError =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _waitCount;

        internal bool InitialWaitResult { get; init; }

        internal bool PostKillExits { get; init; }

        internal Exception? KillFailure { get; init; }

        internal Exception? PostKillWaitFailure { get; init; }

        internal List<int> WaitTimeouts { get; } = [];

        internal int KillCount { get; private set; }

        public int ExitCode => 1;

        public bool Start() => true;

        public Task<string> ReadStandardOutputToEndAsync() => _standardOutput.Task;

        public Task<string> ReadStandardErrorToEndAsync() => _standardError.Task;

        public bool WaitForExit(int milliseconds)
        {
            WaitTimeouts.Add(milliseconds);
            _waitCount++;
            if (_waitCount == 1) return InitialWaitResult;
            if (PostKillWaitFailure is not null) throw PostKillWaitFailure;
            return PostKillExits;
        }

        public void Kill()
        {
            KillCount++;
            if (KillFailure is not null) throw KillFailure;
        }

        internal void ReleaseDrain()
        {
            _standardOutput.TrySetResult("");
            _standardError.TrySetResult("");
        }

        public void Dispose() { }
    }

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
