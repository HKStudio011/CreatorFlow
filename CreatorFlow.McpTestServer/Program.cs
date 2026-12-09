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

        var fork = mode == "during-fork";
        await WaitForFileAsync(Path.Combine(stateDirectory, fork ? "fork.ready" : "tree.ready"));
        await RunMcpSmokeAsync(publishMarker: mode is "compatible" or "handle-isolation");

        if (mode == "before-publish")
        {
            WriteAtomic(Path.Combine(stateDirectory, "before-publish.ready"), "ready");
            await Task.Delay(Timeout.InfiniteTimeSpan);
            return;
        }

        if (fork)
        {
            var forkPids = ReadTreePids(stateDirectory);
            Console.WriteLine($"FORK_READY {forkPids[0]} {forkPids[1]} {forkPids[2]}");
            await Console.Out.FlushAsync();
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
            Console.WriteLine($"HANDLES secretRead={secretReadSame} secretWrite={secretWriteSame} job={jobSame}");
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
        var child = StartChild(stateDirectory, mode);
        s_keepAlive.Add(child);
        if (mode == "handle-isolation")
        {
            ProbeInheritedHandle(stateDirectory, "secret-read", int.Parse(args[3], CultureInfo.InvariantCulture), ParseHandle(args[4]));
            ProbeInheritedHandle(stateDirectory, "secret-write", int.Parse(args[3], CultureInfo.InvariantCulture), ParseHandle(args[5]));
            ProbeInheritedHandle(stateDirectory, "job", int.Parse(args[3], CultureInfo.InvariantCulture), ParseHandle(args[6]));
            Console.Error.WriteLine("DELAYED_STDERR_OK");
            await Console.Error.FlushAsync();
        }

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

    private static void ProbeInheritedHandle(string stateDirectory, string name, int hostPid, IntPtr candidate)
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
        WriteAtomic(
            Path.Combine(stateDirectory, name + ".probe"),
            string.Join(Environment.NewLine, duplicated ? "1" : "0", error, target));
    }

    private static bool ProbeMatchesOriginal(string stateDirectory, string name, SafeHandle original)
    {
        var lines = File.ReadAllLines(Path.Combine(stateDirectory, name + ".probe"));
        if (lines[0] != "1") return false;
        var duplicate = (IntPtr)long.Parse(lines[2], CultureInfo.InvariantCulture);
        try
        {
            return OwnershipNative.CompareObjectHandles(original.DangerousGetHandle(), duplicate);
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

    [DllImport("kernel32.dll", SetLastError = true)]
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
