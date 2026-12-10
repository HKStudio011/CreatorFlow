using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using ModelContextProtocol.Client;

namespace CreatorFlow.Core.Mcp.Processes;

/// <summary>Result of probing the Linux tools required for parent-death protection.</summary>
internal sealed record LinuxPrerequisitesProbeResult(
    bool SetsidAvailable,
    bool SetprivAvailable,
    bool ParentDeathSignalSupported);

/// <summary>Probe boundary for deterministic Linux prerequisite tests.</summary>
internal interface ILinuxPrerequisitesProbe
{
    LinuxPrerequisitesProbeResult Probe();
}

/// <summary>Factory boundary for Linux probe processes.</summary>
internal interface ILinuxProbeProcessFactory
{
    ILinuxProbeProcess Create(ProcessStartInfo startInfo);
}

/// <summary>Bounded operations required from one Linux probe process.</summary>
internal interface ILinuxProbeProcess : IDisposable
{
    int ExitCode { get; }

    bool Start();

    Task<string> ReadStandardOutputToEndAsync();

    Task<string> ReadStandardErrorToEndAsync();

    bool WaitForExit(int milliseconds);

    void Kill();
}

/// <summary>Builds protected Linux stdio launches without invoking a shell.</summary>
internal static class LinuxProcessLauncher
{
    private const int ProbeTimeoutMilliseconds = 5000;
    private static readonly BlockingCollection<LaunchRequest> Launches = new();

    static LinuxProcessLauncher()
    {
        var spawningThread = new Thread(ProcessLaunchRequests)
        {
            IsBackground = true,
            Name = "CreatorFlow Linux MCP spawner",
        };
        spawningThread.Start();
    }

    internal static ProcessStartInfo CreateStartInfo(StdioClientTransportOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Command);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var startInfo = new ProcessStartInfo
        {
            FileName = "setsid",
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = options.WorkingDirectory ?? Environment.CurrentDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
        };
        startInfo.ArgumentList.Add("setpriv");
        startInfo.ArgumentList.Add("--pdeathsig");
        startInfo.ArgumentList.Add("SIGKILL");
        startInfo.ArgumentList.Add("--");
        startInfo.ArgumentList.Add(options.Command);
        foreach (var argument in options.Arguments ?? [])
        {
            ArgumentNullException.ThrowIfNull(argument);
            startInfo.ArgumentList.Add(argument);
        }

        if (!options.InheritEnvironmentVariables) startInfo.Environment.Clear();
        if (options.EnvironmentVariables is not null)
        {
            foreach (var pair in options.EnvironmentVariables)
            {
                if (pair.Value is null) startInfo.Environment.Remove(pair.Key);
                else startInfo.Environment[pair.Key] = pair.Value;
            }
        }

        return startInfo;
    }

    internal static IOwnedProcess Start(
        StdioClientTransportOptions options,
        ILinuxPrerequisitesProbe? probe,
        Func<ProcessStartInfo, Process?>? startProcess)
    {
        ArgumentNullException.ThrowIfNull(options);
        probe ??= SystemPrerequisitesProbe.Instance;
        startProcess ??= Process.Start;
        EnsurePrerequisites(probe);

        var request = new LaunchRequest(CreateStartInfo(options), startProcess, options.Command!);
        Launches.Add(request);
        return request.Completion.Task.GetAwaiter().GetResult();
    }

    private static void EnsurePrerequisites(ILinuxPrerequisitesProbe probe)
    {
        LinuxPrerequisitesProbeResult result;
        try
        {
            result = probe.Probe();
        }
        catch (LinuxPrerequisitesException)
        {
            throw;
        }
        catch (Exception error)
        {
            throw new LinuxPrerequisitesException(
                "Linux stdio prerequisite probe failed. Install util-linux and verify that setsid and " +
                "setpriv --pdeathsig SIGKILL work; CreatorFlow does not use an unmanaged fallback.",
                error);
        }

        if (!result.SetsidAvailable)
            throw MissingPrerequisite("setsid");
        if (!result.SetprivAvailable)
            throw MissingPrerequisite("setpriv");
        if (!result.ParentDeathSignalSupported)
        {
            throw new LinuxPrerequisitesException(
                "Linux stdio requires setpriv with --pdeathsig SIGKILL support. Install or upgrade " +
                "util-linux; CreatorFlow does not launch an unmanaged stdio process without it.");
        }
    }

    private static LinuxPrerequisitesException MissingPrerequisite(string tool) =>
        new($"Linux stdio requires '{tool}' from util-linux, but it is unavailable or its probe failed. " +
            "Install util-linux and retry; CreatorFlow does not launch an unmanaged stdio process without it.");

    private static void ProcessLaunchRequests()
    {
        foreach (var request in Launches.GetConsumingEnumerable())
        {
            try
            {
                var process = request.StartProcess(request.StartInfo) ??
                              throw new IOException("Process.Start returned no Linux stdio process instance.");
                request.Completion.TrySetResult(new DotNetOwnedProcess(process));
            }
            catch (Exception error)
            {
                request.Completion.TrySetException(new LinuxPrerequisitesException(
                    $"Linux stdio could not launch '{request.Command}' with setsid and " +
                    "setpriv --pdeathsig SIGKILL. Verify the command and install or upgrade util-linux; " +
                    "CreatorFlow does not use an unmanaged fallback launcher.",
                    error));
            }
        }
    }

    private sealed class LaunchRequest(
        ProcessStartInfo startInfo,
        Func<ProcessStartInfo, Process?> startProcess,
        string command)
    {
        internal ProcessStartInfo StartInfo { get; } = startInfo;

        internal Func<ProcessStartInfo, Process?> StartProcess { get; } = startProcess;

        internal string Command { get; } = command;

        internal TaskCompletionSource<IOwnedProcess> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed class SystemPrerequisitesProbe : ILinuxPrerequisitesProbe
    {
        internal static readonly SystemPrerequisitesProbe Instance = new();
        private readonly ILinuxProbeProcessFactory _processFactory;
        private readonly int _timeoutMilliseconds;

        internal SystemPrerequisitesProbe(
            ILinuxProbeProcessFactory? processFactory = null,
            int timeoutMilliseconds = ProbeTimeoutMilliseconds)
        {
            if (timeoutMilliseconds <= 0) throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds));
            _processFactory = processFactory ?? new DefaultProcessFactory();
            _timeoutMilliseconds = timeoutMilliseconds;
        }

        public LinuxPrerequisitesProbeResult Probe()
        {
            var setsidAvailable = ProbeCommand("setsid", "--version");
            var setprivAvailable = ProbeCommand("setpriv", "--version");
            var parentDeathSignalSupported = setprivAvailable &&
                ProbeCommand("setpriv", "--pdeathsig", "SIGKILL", "--", "true");
            return new LinuxPrerequisitesProbeResult(
                setsidAvailable,
                setprivAvailable,
                parentDeathSignalSupported);
        }

        private bool ProbeCommand(string fileName, params string[] arguments)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

            using var process = _processFactory.Create(startInfo);
            try
            {
                if (!process.Start()) return false;
            }
            catch (Win32Exception)
            {
                return false;
            }

            var standardOutput = process.ReadStandardOutputToEndAsync();
            var standardError = process.ReadStandardErrorToEndAsync();
            bool exited;
            try
            {
                exited = process.WaitForExit(_timeoutMilliseconds);
            }
            catch (Exception error)
            {
                throw new IOException($"Linux prerequisite probe '{fileName}' wait failed.", error);
            }

            if (!exited)
            {
                var timeoutError = new TimeoutException(
                    $"Linux prerequisite probe '{fileName}' exceeded {_timeoutMilliseconds} ms.");
                var postKillDeadline = Stopwatch.StartNew();
                try
                {
                    process.Kill();
                }
                catch (Exception error)
                {
                    throw new IOException(
                        $"Linux prerequisite probe '{fileName}' could not be killed after its timeout.",
                        error);
                }

                try
                {
                    exited = process.WaitForExit(RemainingMilliseconds(postKillDeadline));
                }
                catch (Exception error)
                {
                    throw new IOException(
                        $"Linux prerequisite probe '{fileName}' post-kill wait failed.",
                        error);
                }

                if (!exited)
                {
                    throw new IOException(
                        $"Linux prerequisite probe '{fileName}' did not exit within its post-kill deadline.",
                        new TimeoutException($"Post-kill wait exceeded {_timeoutMilliseconds} ms."));
                }

                DrainStandardIo(
                    fileName,
                    standardOutput,
                    standardError,
                    TimeSpan.FromMilliseconds(RemainingMilliseconds(postKillDeadline)));
                throw new IOException($"Linux prerequisite probe '{fileName}' timed out.", timeoutError);
            }

            DrainStandardIo(
                fileName,
                standardOutput,
                standardError,
                TimeSpan.FromMilliseconds(_timeoutMilliseconds));
            return process.ExitCode == 0;
        }

        private static void DrainStandardIo(
            string fileName,
            Task<string> standardOutput,
            Task<string> standardError,
            TimeSpan timeout)
        {
            try
            {
                Task.WhenAll(standardOutput, standardError)
                    .WaitAsync(timeout)
                    .GetAwaiter()
                    .GetResult();
            }
            catch (Exception error)
            {
                throw new IOException($"Linux prerequisite probe '{fileName}' stdio drain failed or timed out.", error);
            }
        }

        private int RemainingMilliseconds(Stopwatch deadline)
        {
            var remaining = _timeoutMilliseconds - deadline.Elapsed.TotalMilliseconds;
            return remaining <= 0 ? 0 : (int)Math.Ceiling(remaining);
        }

        private sealed class DefaultProcessFactory : ILinuxProbeProcessFactory
        {
            public ILinuxProbeProcess Create(ProcessStartInfo startInfo) => new DefaultProcess(startInfo);
        }

        private sealed class DefaultProcess(ProcessStartInfo startInfo) : ILinuxProbeProcess
        {
            private readonly Process _process = new() { StartInfo = startInfo };

            public int ExitCode => _process.ExitCode;

            public bool Start() => _process.Start();

            public Task<string> ReadStandardOutputToEndAsync() => _process.StandardOutput.ReadToEndAsync();

            public Task<string> ReadStandardErrorToEndAsync() => _process.StandardError.ReadToEndAsync();

            public bool WaitForExit(int milliseconds) => _process.WaitForExit(milliseconds);

            public void Kill() => _process.Kill(entireProcessTree: true);

            public void Dispose() => _process.Dispose();
        }
    }
}
