using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CreatorFlow.Core.Mcp.Processes;
using CreatorFlow.McpTestServer;
using Microsoft.Win32.SafeHandles;
using Microsoft.AspNetCore.HostFiltering;
using ModelContextProtocol.Client;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

if (args.Length >= 1 && args[0] == "--ownership-host")
{
    await OwnershipAcceptance.RunHostAsync(args);
    return;
}

if (args.Length >= 1 && args[0] == "--linux-ownership-monitor")
{
    await OwnershipAcceptance.RunLinuxMonitorAsync(args);
    return;
}

if (args.Length >= 1 && args[0] == "--linux-ownership-host")
{
    await OwnershipAcceptance.RunLinuxHostAsync(args);
    return;
}

if (args.Length >= 1 && args[0] == "--linux-owned-root")
{
    await OwnershipAcceptance.RunLinuxOwnedRootAsync(args);
    return;
}

if (args.Length >= 1 && args[0] == "--ownership-root")
{
    await OwnershipAcceptance.RunRootAsync(args);
    return;
}

if (args.Length >= 1 && args[0] == "--ownership-child")
{
    await OwnershipAcceptance.RunChildAsync(args);
    return;
}

if (args.Length >= 1 && args[0] == "--ownership-grandchild")
{
    await Task.Delay(Timeout.InfiniteTimeSpan);
    return;
}

if (args.Length == 1 && args[0] == "--child")
{
    await Task.Delay(Timeout.InfiniteTimeSpan);
    return;
}

if (args.Length >= 1 && args[0] == "--report-args")
{
    Console.WriteLine(JsonSerializer.Serialize(args.Skip(1)));
    return;
}

if (args.Length == 2 && args[0] == "--transport" &&
    args[1] is "stdio" or "stdio-unresponsive" or "stdio-initialize-unresponsive")
{
    var unresponsive = args[1] is "stdio-unresponsive" or "stdio-initialize-unresponsive";
    var nonCooperativeInitialization = args[1] == "stdio-initialize-unresponsive";
    System.Diagnostics.Process? child = null;
    try
    {
        if (unresponsive)
        {
            var childStartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? "dotnet",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            childStartInfo.ArgumentList.Add(typeof(AcceptanceTools).Assembly.Location);
            childStartInfo.ArgumentList.Add("--child");
            child = System.Diagnostics.Process.Start(childStartInfo)
                ?? throw new InvalidOperationException("Could not start the unresponsive child fixture.");
            Environment.SetEnvironmentVariable("CREATORFLOW_TEST_CHILD_PID", child.Id.ToString());
        }

        if (nonCooperativeInitialization)
        {
            var pidFile = Environment.GetEnvironmentVariable("CREATORFLOW_TEST_PID_FILE");
            if (!string.IsNullOrEmpty(pidFile))
                File.WriteAllLines(pidFile, [Environment.ProcessId.ToString(), child!.Id.ToString()]);
            await Task.Delay(Timeout.InfiniteTimeSpan);
            return;
        }

        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Services.AddMcpServer()
            .WithStdioServerTransport()
            .WithTools<AcceptanceTools>();

        await builder.Build().RunAsync();
        if (unresponsive) await Task.Delay(Timeout.InfiniteTimeSpan);
    }
    finally
    {
        if (child is not null)
        {
            try
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // The child exited before fixture cleanup.
            }
            child.Dispose();
        }
    }
    return;
}

if (args.Length >= 2 && args[0] == "--transport" && args[1] == "http")
{
    var builder = WebApplication.CreateBuilder(args);
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Services.Configure<HostFilteringOptions>(options =>
    {
        options.AllowedHosts = ["localhost", "127.0.0.1", "[::1]"];
        options.AllowEmptyHosts = false;
    });
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
    builder.Services.AddMcpServer()
        .WithHttpTransport(options => options.Stateless = true)
        .WithTools<AcceptanceTools>();

    var app = builder.Build();
    app.UseHostFiltering();
    app.MapMcp("/mcp");
    await app.StartAsync();

    var addresses = app.Services.GetRequiredService<IServer>().Features
        .Get<IServerAddressesFeature>()?.Addresses;
    var address = addresses?.SingleOrDefault() ?? throw new InvalidOperationException("The HTTP test server has no address.");
    Console.WriteLine($"READY {address.TrimEnd('/')}/mcp");
    await Console.Out.FlushAsync();
    await app.WaitForShutdownAsync();
    return;
}

Console.Error.WriteLine("Usage: CreatorFlow.McpTestServer --transport stdio|http");
Environment.ExitCode = 2;

internal static class OwnershipAcceptance
{
    private static readonly List<IDisposable> s_keepAlive = [];
    private static WindowsOwnedProcess? s_root;
    private static McpClient? s_client;

    internal static async Task RunLinuxMonitorAsync(string[] args)
    {
        if (args.Length != 2) throw new ArgumentException("linux-ownership-monitor requires a state directory.");
        var stateDirectory = args[1];
        Directory.CreateDirectory(stateDirectory);
        if (OwnershipNative.prctl_set(36, (IntPtr)1, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) != 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not enable PR_SET_CHILD_SUBREAPER.");
        var applicationPath = Environment.ProcessPath ?? throw new InvalidOperationException("No test server apphost.");
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = applicationPath,
            WorkingDirectory = Path.GetDirectoryName(applicationPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("--linux-ownership-host");
        startInfo.ArgumentList.Add(stateDirectory);
        var host = System.Diagnostics.Process.Start(startInfo) ??
                   throw new InvalidOperationException("Could not start the Linux ownership host.");
        _ = host.StandardOutput.ReadToEndAsync(CancellationToken.None);
        _ = host.StandardError.ReadToEndAsync(CancellationToken.None);
        WriteAtomic(
            Path.Combine(stateDirectory, "host.pid"),
            host.Id.ToString(CultureInfo.InvariantCulture));
        Console.WriteLine($"MONITOR_READY {Environment.ProcessId} {host.Id}");
        await Console.Out.FlushAsync();
        await WaitForFileAsync(Path.Combine(stateDirectory, "owned-root.pid"));
        var rootId = int.Parse(
            await File.ReadAllTextAsync(Path.Combine(stateDirectory, "owned-root.pid")),
            CultureInfo.InvariantCulture);

        while (true)
        {
            var exitedId = OwnershipNative.waitpid(-1, out var status, 0);
            if (exitedId < 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not wait for an owned Linux process.");
            if (exitedId == host.Id)
                WriteAtomic(Path.Combine(stateDirectory, "host.wait-status"), $"{exitedId} {status}");
            if (exitedId == rootId)
            {
                WriteAtomic(Path.Combine(stateDirectory, "owned-root.wait-status"), $"{exitedId} {status}");
                break;
            }
        }

        // Observation/reaping only: no process termination or managed ownership cleanup happens here.
        await Task.Delay(Timeout.InfiniteTimeSpan);
        GC.KeepAlive(host);
    }

    internal static async Task RunLinuxHostAsync(string[] args)
    {
        if (args.Length != 2) throw new ArgumentException("linux-ownership-host requires a state directory.");
        var stateDirectory = args[1];
        Directory.CreateDirectory(stateDirectory);
        var applicationPath = Environment.ProcessPath ?? throw new InvalidOperationException("No test server apphost.");
        var rootOptions = new StdioClientTransportOptions
        {
            Command = applicationPath,
            Arguments = ["--linux-owned-root", stateDirectory],
            WorkingDirectory = stateDirectory,
            InheritEnvironmentVariables = false,
            EnvironmentVariables = StdioClientTransportOptions.GetDefaultEnvironmentVariables(),
        };
        rootOptions.EnvironmentVariables["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(
            RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        var root = OwnedProcessFactory.Create(rootOptions);
        WriteAtomic(
            Path.Combine(stateDirectory, "owned-root.pid"),
            root.Id.ToString(CultureInfo.InvariantCulture));
        var controlStartInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "setsid",
            WorkingDirectory = stateDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        controlStartInfo.Environment.Clear();
        foreach (var pair in StdioClientTransportOptions.GetDefaultEnvironmentVariables())
            controlStartInfo.Environment[pair.Key] = pair.Value;
        controlStartInfo.ArgumentList.Add("setpriv");
        controlStartInfo.ArgumentList.Add("--");
        controlStartInfo.ArgumentList.Add("/bin/sleep");
        controlStartInfo.ArgumentList.Add("300");
        var control = System.Diagnostics.Process.Start(controlStartInfo) ??
                      throw new InvalidOperationException("Could not start the setsid-only control process.");
        WriteAtomic(
            Path.Combine(stateDirectory, "setsid-only-control.pid"),
            control.Id.ToString(CultureInfo.InvariantCulture));
        Console.WriteLine($"HOST_READY {Environment.ProcessId}");
        await Console.Out.FlushAsync();

        // Deliberately no using/finally: the regression forcibly kills this host without managed cleanup.
        await Task.Delay(Timeout.InfiniteTimeSpan);
        GC.KeepAlive(root);
        GC.KeepAlive(control);
    }

    internal static async Task RunLinuxOwnedRootAsync(string[] args)
    {
        if (args.Length != 2) throw new ArgumentException("linux-owned-root requires a state directory.");
        var stateDirectory = args[1];
        try
        {
            var parentDeathSignal = -1;
            if (OwnershipNative.prctl(2, ref parentDeathSignal, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) != 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read PR_GET_PDEATHSIG.");
            WriteAtomic(
                Path.Combine(stateDirectory, "owned-root-self.pid"),
                Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            WriteAtomic(
                Path.Combine(stateDirectory, "owned-root.pdeathsig"),
                parentDeathSignal.ToString(CultureInfo.InvariantCulture));
            WriteAtomic(Path.Combine(stateDirectory, "owned-root.ready"), "ready");
            await Task.Delay(Timeout.InfiniteTimeSpan);
        }
        catch (Exception error)
        {
            WriteAtomic(Path.Combine(stateDirectory, "owned-root.error"), error.ToString());
            throw;
        }
    }

    internal static async Task RunHostAsync(string[] args)
    {
        if (args.Length != 3) throw new ArgumentException("ownership-host requires a mode and state directory.");
        var mode = args[1];
        var stateDirectory = args[2];
        Directory.CreateDirectory(stateDirectory);
        Console.WriteLine($"HOST_READY {Environment.ProcessId}");
        await Console.Out.FlushAsync();
        if (await Console.In.ReadLineAsync() != "GO") return;

        SafeFileHandle? secretRead = null;
        SafeFileHandle? secretWrite = null;
        SafeKernelHandle? unrelatedJob = null;
        if (mode == "handle-isolation")
        {
            CreateInheritablePipe(out secretRead, out secretWrite);
            unrelatedJob = CreateInheritableJob();
            s_keepAlive.Add(secretRead);
            s_keepAlive.Add(secretWrite);
            s_keepAlive.Add(unrelatedJob);
        }

        var native = mode == "before-resume" ? new SuspendingNativeApi() : null;
        try
        {
            s_root = WindowsOwnedProcess.Start(CreateRootOptions(
                mode,
                stateDirectory,
                secretRead,
                secretWrite,
                unrelatedJob), native);
        }
        catch (Win32Exception error) when (mode == "incompatible")
        {
            var message = error.Message.Replace('\r', ' ').Replace('\n', ' ');
            Console.WriteLine($"START_ERROR {error.NativeErrorCode} {message}");
            await Console.Out.FlushAsync();
            return;
        }

        WriteAtomic(
            Path.Combine(stateDirectory, "owned-root.pid"),
            s_root.Id.ToString(CultureInfo.InvariantCulture));
        WriteAtomic(Path.Combine(stateDirectory, "host.stage"), "owned-root");
        if (mode == "handle-isolation")
        {
            WriteAtomic(Path.Combine(stateDirectory, "host.stage"), "duplicating-control");
            DuplicatePositiveControl(stateDirectory, secretRead!);
            WriteAtomic(Path.Combine(stateDirectory, "host.stage"), "control-published");
        }

        if (mode == "during-fork")
        {
            await WaitForFileAsync(Path.Combine(stateDirectory, "root-fork-blocked.ready"));
            await Task.Delay(Timeout.InfiniteTimeSpan);
            return;
        }

        WriteAtomic(Path.Combine(stateDirectory, "host.stage"), "waiting-tree");
        await WaitForFileAsync(Path.Combine(stateDirectory, "tree.ready"));
        WriteAtomic(Path.Combine(stateDirectory, "host.stage"), "tree-ready");
        await RunMcpSmokeAsync(publishMarker: mode is "compatible" or "handle-isolation");
        WriteAtomic(Path.Combine(stateDirectory, "host.stage"), "mcp-complete");

        if (mode == "before-publish")
        {
            WriteAtomic(Path.Combine(stateDirectory, "before-publish.ready"), "ready");
            await Task.Delay(Timeout.InfiniteTimeSpan);
            return;
        }

        if (mode == "compatible")
        {
            Console.WriteLine($"INNER_JOB {IsInOwnedJob(s_root)}");
            await Console.Out.FlushAsync();
        }

        if (mode == "handle-isolation")
        {
            var secretReadSame = ProbeMatchesOriginal(stateDirectory, "secret-read", secretRead!);
            var secretWriteSame = ProbeMatchesOriginal(stateDirectory, "secret-write", secretWrite!);
            var jobSame = ProbeMatchesOriginal(stateDirectory, "job", unrelatedJob!);
            var controlSame = ProbeMatchesOriginal(stateDirectory, "positive-control", secretRead!);
            Console.WriteLine($"HANDLES secretRead={secretReadSame} secretWrite={secretWriteSame} job={jobSame} control={controlSame}");
            await Console.Out.FlushAsync();

            using var stderrReader = new StreamReader(
                s_root.StandardError,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: false,
                bufferSize: 1024,
                leaveOpen: true);
            var stderrMarker = await stderrReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (stderrMarker != "DELAYED_STDERR_OK")
                throw new InvalidOperationException($"Unexpected delayed stderr marker '{stderrMarker}'.");
            Console.WriteLine("STDERR DELAYED_STDERR_OK");
            await Console.Out.FlushAsync();
        }

        var pids = ReadTreePids(stateDirectory);
        Console.WriteLine($"PIDS {pids[0]} {pids[1]} {pids[2]}");
        await Console.Out.FlushAsync();
        await Task.Delay(Timeout.InfiniteTimeSpan);
    }

    internal static async Task RunRootAsync(string[] args)
    {
        if (args.Length != 7) throw new ArgumentException("ownership-root requires state, mode, host and handle arguments.");
        var stateDirectory = args[1];
        var mode = args[2];
        WriteAtomic(Path.Combine(stateDirectory, "root.pid"), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        WriteAtomic(Path.Combine(stateDirectory, "root.stage"), "root-started");
        var child = StartChild(stateDirectory, mode);
        s_keepAlive.Add(child);
        WriteAtomic(Path.Combine(stateDirectory, "root.stage"), "child-started");
        if (mode == "handle-isolation")
        {
            WriteAtomic(Path.Combine(stateDirectory, "root.stage"), "probing-candidates");
            var hostPid = int.Parse(args[3], CultureInfo.InvariantCulture);
            ProbeInheritedHandle(stateDirectory, "secret-read", hostPid, ParseHandle(args[4]));
            ProbeInheritedHandle(stateDirectory, "secret-write", hostPid, ParseHandle(args[5]));
            ProbeInheritedHandle(stateDirectory, "job", hostPid, ParseHandle(args[6]));
            var controlPath = Path.Combine(stateDirectory, "positive-control.handle");
            WriteAtomic(Path.Combine(stateDirectory, "root.stage"), "waiting-control");
            await WaitForFileAsync(controlPath);
            WriteAtomic(Path.Combine(stateDirectory, "root.stage"), "probing-control");
            ProbeInheritedHandle(
                stateDirectory,
                "positive-control",
                hostPid,
                ParseHandle(await File.ReadAllTextAsync(controlPath)),
                closeCandidate: true);
            WriteAtomic(Path.Combine(stateDirectory, "root.stage"), "control-probed");
            Console.Error.WriteLine("DELAYED_STDERR_OK");
            await Console.Error.FlushAsync();
        }

        WriteAtomic(Path.Combine(stateDirectory, "root.stage"), "mcp-starting");
        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Services.AddMcpServer()
            .WithStdioServerTransport()
            .WithTools<AcceptanceTools>();
        await builder.Build().RunAsync();
    }

    internal static async Task RunChildAsync(string[] args)
    {
        if (args.Length != 3) throw new ArgumentException("ownership-child requires a state directory and mode.");
        var stateDirectory = args[1];
        var mode = args[2];
        WriteAtomic(Path.Combine(stateDirectory, "child.pid"), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        int grandchildId;
        if (mode == "during-fork")
        {
            grandchildId = StartSuspendedGrandchild(stateDirectory);
        }
        else
        {
            var grandchild = new System.Diagnostics.ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? throw new InvalidOperationException("No test server apphost."),
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            grandchild.ArgumentList.Add("--ownership-grandchild");
            grandchild.ArgumentList.Add(stateDirectory);
            var process = System.Diagnostics.Process.Start(grandchild)
                ?? throw new InvalidOperationException("Could not start the ownership grandchild.");
            s_keepAlive.Add(process);
            grandchildId = process.Id;
        }

        WriteAtomic(Path.Combine(stateDirectory, "grandchild.pid"), grandchildId.ToString(CultureInfo.InvariantCulture));
        WriteAtomic(
            Path.Combine(stateDirectory, mode == "during-fork" ? "fork.ready" : "tree.ready"),
            "ready");
        await Task.Delay(Timeout.InfiniteTimeSpan);
    }

    private static StdioClientTransportOptions CreateRootOptions(
        string mode,
        string stateDirectory,
        SafeFileHandle? secretRead,
        SafeFileHandle? secretWrite,
        SafeKernelHandle? unrelatedJob)
    {
        var applicationPath = Environment.ProcessPath ?? throw new InvalidOperationException("No test server apphost.");
        return new StdioClientTransportOptions
        {
            Command = applicationPath,
            Arguments =
            [
                "--ownership-root",
                stateDirectory,
                mode,
                Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
                HandleValue(secretRead),
                HandleValue(secretWrite),
                HandleValue(unrelatedJob),
            ],
            WorkingDirectory = Path.GetDirectoryName(applicationPath),
            InheritEnvironmentVariables = false,
            EnvironmentVariables = StdioClientTransportOptions.GetDefaultEnvironmentVariables(),
        };
    }

    private static System.Diagnostics.Process StartChild(string stateDirectory, string mode)
    {
        if (mode == "during-fork") return StartChildAndBlockInFork(stateDirectory);
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = Environment.ProcessPath ?? throw new InvalidOperationException("No test server apphost."),
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("--ownership-child");
        startInfo.ArgumentList.Add(stateDirectory);
        startInfo.ArgumentList.Add(mode);
        return System.Diagnostics.Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the ownership child.");
    }

    private static System.Diagnostics.Process StartChildAndBlockInFork(string stateDirectory)
    {
        var applicationPath = Environment.ProcessPath ?? throw new InvalidOperationException("No test server apphost.");
        var startup = new WindowsProcessNative.STARTUPINFO
        {
            cb = (uint)Marshal.SizeOf<WindowsProcessNative.STARTUPINFO>(),
        };
        var commandLine = new StringBuilder(
            $"\"{applicationPath}\" --ownership-child \"{stateDirectory}\" during-fork");
        if (!OwnershipNative.CreateProcessW(
                applicationPath,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                WindowsProcessNative.CREATE_NO_WINDOW | WindowsProcessNative.CREATE_UNICODE_ENVIRONMENT,
                IntPtr.Zero,
                Path.GetDirectoryName(applicationPath),
                ref startup,
                out var information))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not start the child from the root fork operation.");

        // Root remains inside its spawn operation with real native handles while the descendants run.
        var childId = unchecked((int)information.dwProcessId);
        WriteAtomic(
            Path.Combine(stateDirectory, "root-fork-child.pid"),
            childId.ToString(CultureInfo.InvariantCulture));
        while (!File.Exists(Path.Combine(stateDirectory, "fork.ready"))) Thread.Sleep(25);
        var publishedChildId = int.Parse(
            File.ReadAllText(Path.Combine(stateDirectory, "child.pid")),
            CultureInfo.InvariantCulture);
        if (publishedChildId != childId)
            throw new InvalidOperationException("Root fork PID and child-published PID differ.");
        WriteAtomic(
            Path.Combine(stateDirectory, "root-fork-blocked.ready"),
            childId.ToString(CultureInfo.InvariantCulture));
        new ManualResetEventSlim(false).Wait();
        throw new InvalidOperationException("The root fork gate was released unexpectedly.");
    }

    private static async Task RunMcpSmokeAsync(bool publishMarker)
    {
        s_client = await McpClient.CreateAsync(new StreamClientTransport(s_root!.StandardInput, s_root.StandardOutput));
        var tools = await s_client.ListToolsAsync();
        const string token = "ownership-mcp-ok";
        var result = await tools.Single(tool => tool.ProtocolTool.Name == "echo")
            .CallAsync(new Dictionary<string, object?> { ["text"] = token });
        var text = ((TextContentBlock)result.Content.Single()).Text;
        if (text != token) throw new InvalidOperationException("The real MCP echo did not round-trip.");
        if (publishMarker)
        {
            Console.WriteLine("MCP_OK ownership-mcp-ok");
            await Console.Out.FlushAsync();
        }
    }

    private static int[] ReadTreePids(string stateDirectory)
    {
        var pids = new[]
        {
            int.Parse(File.ReadAllText(Path.Combine(stateDirectory, "root.pid")), CultureInfo.InvariantCulture),
            int.Parse(File.ReadAllText(Path.Combine(stateDirectory, "child.pid")), CultureInfo.InvariantCulture),
            int.Parse(File.ReadAllText(Path.Combine(stateDirectory, "grandchild.pid")), CultureInfo.InvariantCulture),
        };
        if (pids[0] != s_root!.Id) throw new InvalidOperationException("Published root PID does not match the owned process.");
        return pids;
    }

    private static bool IsInOwnedJob(WindowsOwnedProcess root)
    {
        var job = (WindowsJobObject)(typeof(WindowsOwnedProcess)
            .GetField("_job", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(root) ?? throw new InvalidOperationException("Owned Job field is missing."));
        var rawProcess = OwnershipNative.OpenProcess(0x1000, false, root.Id);
        if (rawProcess == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        using var process = new SafeKernelHandle(rawProcess);
        if (!OwnershipNative.IsProcessInJob(process, job.Handle, out var result))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return result;
    }

    private static void CreateInheritablePipe(out SafeFileHandle read, out SafeFileHandle write)
    {
        var attributes = new WindowsProcessNative.SECURITY_ATTRIBUTES
        {
            nLength = (uint)Marshal.SizeOf<WindowsProcessNative.SECURITY_ATTRIBUTES>(),
            bInheritHandle = true,
        };
        if (!WindowsProcessNative.CreatePipe(out var rawRead, out var rawWrite, ref attributes, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        read = new SafeFileHandle(rawRead, ownsHandle: true);
        write = new SafeFileHandle(rawWrite, ownsHandle: true);
    }

    private static SafeKernelHandle CreateInheritableJob()
    {
        var attributes = new WindowsProcessNative.SECURITY_ATTRIBUTES
        {
            nLength = (uint)Marshal.SizeOf<WindowsProcessNative.SECURITY_ATTRIBUTES>(),
            bInheritHandle = true,
        };
        var attributesPointer = Marshal.AllocHGlobal(Marshal.SizeOf(attributes));
        try
        {
            Marshal.StructureToPtr(attributes, attributesPointer, fDeleteOld: false);
            var raw = WindowsProcessNative.CreateJobObjectW(attributesPointer, null);
            if (raw == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            return new SafeKernelHandle(raw);
        }
        finally
        {
            Marshal.FreeHGlobal(attributesPointer);
        }
    }

    private static void DuplicatePositiveControl(string stateDirectory, SafeFileHandle original)
    {
        var rawRoot = OwnershipNative.OpenProcess(0x0040, false, s_root!.Id);
        if (rawRoot == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        using var root = new SafeKernelHandle(rawRoot);
        if (!OwnershipNative.DuplicateHandle(
                OwnershipNative.GetCurrentProcess(),
                original.DangerousGetHandle(),
                root,
                out var control,
                0,
                false,
                0x0002))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the deliberate handle-isolation positive control.");
        WriteAtomic(
            Path.Combine(stateDirectory, "positive-control.handle"),
            control.ToInt64().ToString(CultureInfo.InvariantCulture));
    }

    private static void ProbeInheritedHandle(
        string stateDirectory,
        string name,
        int hostPid,
        IntPtr candidate,
        bool closeCandidate = false)
    {
        var rawHost = OwnershipNative.OpenProcess(0x0040, false, hostPid);
        if (rawHost == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        using var host = new SafeKernelHandle(rawHost);
        var duplicated = OwnershipNative.DuplicateHandle(
            OwnershipNative.GetCurrentProcess(),
            candidate,
            host,
            out var target,
            0,
            false,
            0x0002);
        var error = duplicated ? 0 : Marshal.GetLastWin32Error();
        if (!duplicated && error != 6)
            throw new Win32Exception(error, $"Handle-isolation probe '{name}' failed for a reason other than ERROR_INVALID_HANDLE.");
        WriteAtomic(
            Path.Combine(stateDirectory, name + ".probe"),
            string.Join(Environment.NewLine, duplicated ? "1" : "0", error, target));
        if (duplicated && closeCandidate) WindowsProcessNative.CloseHandle(candidate);
    }

    private static bool ProbeMatchesOriginal(string stateDirectory, string name, SafeHandle original)
    {
        var lines = File.ReadAllLines(Path.Combine(stateDirectory, name + ".probe"));
        if (lines.Length != 3) throw new InvalidDataException($"Handle probe '{name}' is incomplete.");
        if (lines[0] != "1")
        {
            var error = int.Parse(lines[1], CultureInfo.InvariantCulture);
            if (error == 6) return false;
            throw new InvalidOperationException($"Handle probe '{name}' failed closed with native error {error}.");
        }

        var duplicate = (IntPtr)long.Parse(lines[2], CultureInfo.InvariantCulture);
        try
        {
            var same = OwnershipNative.CompareObjectHandles(original.DangerousGetHandle(), duplicate);
            if (!same)
                throw new InvalidOperationException(
                    $"Handle probe '{name}' duplicated a different object, so non-inheritance was not proven.");
            return true;
        }
        finally
        {
            WindowsProcessNative.CloseHandle(duplicate);
        }
    }

    private static int StartSuspendedGrandchild(string stateDirectory)
    {
        var applicationPath = Environment.ProcessPath ?? throw new InvalidOperationException("No test server apphost.");
        var startup = new WindowsProcessNative.STARTUPINFO
        {
            cb = (uint)Marshal.SizeOf<WindowsProcessNative.STARTUPINFO>(),
        };
        var commandLine = new StringBuilder($"\"{applicationPath}\" --ownership-grandchild \"{stateDirectory}\"");
        if (!OwnershipNative.CreateProcessW(
                applicationPath,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                WindowsProcessNative.CREATE_SUSPENDED | WindowsProcessNative.CREATE_NO_WINDOW |
                WindowsProcessNative.CREATE_UNICODE_ENVIRONMENT,
                IntPtr.Zero,
                Path.GetDirectoryName(applicationPath),
                ref startup,
                out var information))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the suspended ownership grandchild.");

        // The raw process and thread handles intentionally remain open until the host-death action.
        return unchecked((int)information.dwProcessId);
    }

    private static async Task WaitForFileAsync(string path)
    {
        while (!File.Exists(path)) await Task.Delay(25);
    }

    private static void WriteAtomic(string path, string contents)
    {
        var temporary = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(temporary, contents);
        File.Move(temporary, path, overwrite: true);
    }

    private static string HandleValue(SafeHandle? handle) =>
        handle is null ? "0" : handle.DangerousGetHandle().ToInt64().ToString(CultureInfo.InvariantCulture);

    private static IntPtr ParseHandle(string value) =>
        (IntPtr)long.Parse(value, CultureInfo.InvariantCulture);

    private sealed class SuspendingNativeApi : WindowsProcessNative.Api
    {
        internal override uint ResumeThread(SafeKernelHandle hThread)
        {
            var rootId = OwnershipNative.GetProcessIdOfThread(hThread);
            Console.WriteLine($"SUSPENDED {rootId}");
            Console.Out.Flush();
            new ManualResetEventSlim(false).Wait();
            return base.ResumeThread(hThread);
        }
    }
}

internal static class OwnershipNative
{
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll")]
    internal static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DuplicateHandle(
        IntPtr hSourceProcessHandle,
        IntPtr hSourceHandle,
        SafeKernelHandle hTargetProcessHandle,
        out IntPtr lpTargetHandle,
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwOptions);

    [DllImport("kernelbase.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CompareObjectHandles(IntPtr hFirstObjectHandle, IntPtr hSecondObjectHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsProcessInJob(
        SafeKernelHandle hProcess,
        SafeKernelHandle hJob,
        [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("kernel32.dll")]
    internal static extern uint GetProcessIdOfThread(SafeKernelHandle hThread);

    [DllImport("libc", SetLastError = true)]
    internal static extern int prctl(int option, ref int signal, IntPtr arg3, IntPtr arg4, IntPtr arg5);

    [DllImport("libc", EntryPoint = "prctl", SetLastError = true)]
    internal static extern int prctl_set(int option, IntPtr arg2, IntPtr arg3, IntPtr arg4, IntPtr arg5);

    [DllImport("libc", SetLastError = true)]
    internal static extern int waitpid(int pid, out int status, int options);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CreateProcessW(
        string lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref WindowsProcessNative.STARTUPINFO lpStartupInfo,
        out WindowsProcessNative.PROCESS_INFORMATION lpProcessInformation);
}
