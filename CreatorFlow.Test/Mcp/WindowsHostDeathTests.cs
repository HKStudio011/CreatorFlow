using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using CreatorFlow.Core.Mcp.Processes;
using Microsoft.Win32.SafeHandles;

namespace CreatorFlow.Test.Mcp;

[Collection("Mcp process lifecycle")]
public sealed class WindowsHostDeathTests
{
    [Fact]
    public async Task HostDeath_BeforePidPublish_KillsRootChildAndGrandchild()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OwnershipHostFixture.StartAsync("before-publish", ct);
        await host.AllowRootStartAsync(ct);
        await host.WaitForFileAsync("before-publish.ready", ct);
        var pids = await host.ReadTreePidsAsync(ct);
        var ownedRootId = await host.ReadOwnedRootIdAsync(ct);

        AssertTree(pids, ownedRootId);
        var tree = host.Retain(pids);
        tree.AssertAlive();
        await host.TerminateWithTerminateProcessAsync(ct);
        tree.AssertExited();
    }

    [Fact]
    public async Task HostDeath_BeforeRootResume_KillsSuspendedRoot()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OwnershipHostFixture.StartAsync("before-resume", ct);
        await host.AllowRootStartAsync(ct);
        var marker = await host.ReadMarkerAsync("SUSPENDED", ct);
        var rootId = ParseSinglePid(marker, "SUSPENDED");

        Assert.False(File.Exists(host.StatePath("root.pid")), "The root ran user code before its initial thread was resumed.");
        var root = host.Retain(rootId);
        root.AssertAlive();
        await host.TerminateWithTerminateProcessAsync(ct);
        root.AssertExited();
    }

    [Fact]
    public async Task HostDeath_WhileRootForkIsBlockedAfterChildCreation_KillsRealTree()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OwnershipHostFixture.StartAsync("during-fork", ct);
        await host.AllowRootStartAsync(ct);
        await host.WaitForFileAsync("root-fork-blocked.ready", ct);
        var pids = await host.ReadTreePidsAsync(ct);
        var ownedRootId = await host.ReadOwnedRootIdAsync(ct);

        AssertTree(pids, ownedRootId);
        Assert.Equal(pids[1], await host.ReadPidFileAsync("root-fork-child.pid", ct));
        Assert.True(File.Exists(host.StatePath("fork.ready")));
        Assert.False(File.Exists(host.StatePath("tree.ready")), "The fork fixture completed instead of holding a suspended grandchild.");
        var tree = host.Retain(pids);
        tree.AssertAlive();
        await host.TerminateWithTerminateProcessAsync(ct);
        tree.AssertExited();
    }

    [Fact]
    public async Task Start_UnderCompatibleOuterJob_NestsAndHostDeathKillsTree()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        using var outer = WindowsJobObject.Create();
        await using var host = await OwnershipHostFixture.StartAsync("compatible", ct);
        WindowsOwnershipAssert.Assign(host.Process, outer.Handle);
        await host.AllowRootStartAsync(ct);
        Assert.Equal("MCP_OK ownership-mcp-ok", await host.ReadMarkerAsync("MCP_OK", ct));
        Assert.Equal("INNER_JOB True", await host.ReadMarkerAsync("INNER_JOB", ct));
        var published = await host.ReadMarkerAsync("PIDS", ct);
        var pids = await host.ReadTreePidsAsync(ct);
        var ownedRootId = await host.ReadOwnedRootIdAsync(ct);

        Assert.Equal($"PIDS {pids[0]} {pids[1]} {pids[2]}", published);
        AssertTree(pids, ownedRootId);
        var tree = host.Retain(pids);
        WindowsOwnershipAssert.AssertInJob(tree.HandleAt(0), outer.Handle);
        tree.AssertAlive();
        await host.TerminateWithTerminateProcessAsync(ct);
        tree.AssertExited();
        Assert.Equal(0u, WindowsOwnershipAssert.ActiveProcessCount(outer.Handle));
    }

    [Fact]
    public async Task Start_UnderSaturatedOuterJob_FailsWithClearNativeError()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        using var outer = WindowsJobObject.Create();
        WindowsOwnershipAssert.SaturateOuterJob(outer.Handle);
        await using var host = await OwnershipHostFixture.StartAsync("incompatible", ct);
        WindowsOwnershipAssert.Assign(host.Process, outer.Handle);
        WindowsOwnershipAssert.AssertInJob(host.Process.Id, outer.Handle);
        await host.AllowRootStartAsync(ct);
        var marker = await host.ReadMarkerAsync("START_ERROR", ct);
        await host.Process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.StartsWith("START_ERROR 1816 ", marker, StringComparison.Ordinal);
        Assert.Contains("Could not launch owned process", marker, StringComparison.Ordinal);
        Assert.Contains("Job and stdio handle lists", marker, StringComparison.Ordinal);
        Assert.Equal(0u, WindowsOwnershipAssert.ActiveProcessCount(outer.Handle));
    }

    private static int ParseSinglePid(string marker, string prefix)
    {
        var parts = marker.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, parts.Length);
        Assert.Equal(prefix, parts[0]);
        return int.Parse(parts[1], CultureInfo.InvariantCulture);
    }

    private static void AssertTree(IReadOnlyList<int> pids, int expectedRootId)
    {
        Assert.Equal(3, pids.Count);
        Assert.All(pids, pid => Assert.True(pid > 0));
        Assert.Equal(expectedRootId, pids[0]);
        Assert.Equal(3, pids.Distinct().Count());
    }
}

internal sealed class OwnershipHostFixture : IAsyncDisposable
{
    private readonly List<RetainedProcessSet> _retainedTrees = [];
    private readonly Task<string> _stderr;

    private OwnershipHostFixture(Process process, string stateDirectory)
    {
        Process = process;
        StateDirectory = stateDirectory;
        _stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
    }

    internal Process Process { get; }

    private string StateDirectory { get; }

    internal static async Task<OwnershipHostFixture> StartAsync(string mode, CancellationToken cancellationToken)
    {
        var stateDirectory = Path.Combine(Path.GetTempPath(), "cf ownership host " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stateDirectory);
        var applicationPath = ResolveServerApplicationPath();
        var startInfo = new ProcessStartInfo
        {
            FileName = applicationPath,
            WorkingDirectory = Path.GetDirectoryName(applicationPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("--ownership-host");
        startInfo.ArgumentList.Add(mode);
        startInfo.ArgumentList.Add(stateDirectory);
        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the ownership host.");
        var host = new OwnershipHostFixture(process, stateDirectory);
        try
        {
            var ready = await host.ReadMarkerAsync("HOST_READY", cancellationToken);
            Assert.Equal($"HOST_READY {process.Id}", ready);
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    internal string StatePath(string fileName) => Path.Combine(StateDirectory, fileName);

    internal async Task AllowRootStartAsync(CancellationToken cancellationToken)
    {
        await Process.StandardInput.WriteLineAsync("GO".AsMemory(), cancellationToken);
        await Process.StandardInput.FlushAsync(cancellationToken);
    }

    internal async Task<string> ReadMarkerAsync(string prefix, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        string? line;
        try
        {
            line = await Process.StandardOutput.ReadLineAsync(timeout.Token).AsTask().WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException error)
        {
            throw new InvalidOperationException(
                $"Timed out waiting for '{prefix}'. host='{ReadStage("host")}', root='{ReadStage("root")}', hostExited={Process.HasExited}.",
                error);
        }
        if (line is null)
        {
            string diagnostics;
            try { diagnostics = await _stderr.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None); }
            catch { diagnostics = "<stderr unavailable>"; }
            throw new InvalidOperationException($"Ownership host exited before '{prefix}'. Diagnostics: {diagnostics}");
        }
        Assert.StartsWith(prefix, line, StringComparison.Ordinal);
        return line;
    }

    private string ReadStage(string process)
    {
        try { return File.ReadAllText(StatePath(process + ".stage")); }
        catch { return "<unknown>"; }
    }

    internal async Task WaitForFileAsync(string fileName, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var path = StatePath(fileName);
        while (!File.Exists(path))
            await Task.Delay(25, timeout.Token);
    }

    internal async Task<int[]> ReadTreePidsAsync(CancellationToken cancellationToken) =>
        [
            await ReadPidFileAsync("root.pid", cancellationToken),
            await ReadPidFileAsync("child.pid", cancellationToken),
            await ReadPidFileAsync("grandchild.pid", cancellationToken),
        ];

    internal Task<int> ReadOwnedRootIdAsync(CancellationToken cancellationToken) =>
        ReadPidFileAsync("owned-root.pid", cancellationToken);

    internal async Task<int> ReadPidFileAsync(string fileName, CancellationToken cancellationToken)
    {
        await WaitForFileAsync(fileName, cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (true)
        {
            var text = await File.ReadAllTextAsync(StatePath(fileName), timeout.Token);
            if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0)
                return pid;
            await Task.Delay(25, timeout.Token);
        }
    }

    internal RetainedProcessSet Retain(params int[] pids)
    {
        var retained = RetainedProcessSet.Open(pids);
        _retainedTrees.Add(retained);
        return retained;
    }

    internal async Task TerminateWithTerminateProcessAsync(CancellationToken cancellationToken)
    {
        Assert.False(Process.HasExited, "The ownership host exited before the real TerminateProcess regression action.");
        if (!WindowsOwnershipNative.TerminateProcess(Process.Handle, 0xC0000001))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not TerminateProcess the real ownership host.");
        await Process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!Process.HasExited)
            {
                try { WindowsOwnershipNative.TerminateProcess(Process.Handle, 0xC0000002); }
                catch { }
            }
            try { await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { }
            Process.Dispose();
            try { await _stderr.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch { }

            foreach (var retained in _retainedTrees) retained.Cleanup();
            if (Directory.Exists(StateDirectory)) Directory.Delete(StateDirectory, recursive: true);
        }
        catch
        {
            // This backstop runs only after acceptance assertions and must not mask their result.
        }
    }

    private static string ResolveServerApplicationPath()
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
                "CreatorFlow.McpTestServer.exe");
            return File.Exists(path) ? path : throw new FileNotFoundException("The ownership host apphost was not built.", path);
        }
        throw new DirectoryNotFoundException("Could not locate the repository root from the test output directory.");
    }
}

internal static class WindowsOwnershipAssert
{
    internal static void Assign(Process process, SafeKernelHandle job)
    {
        if (!WindowsOwnershipNative.AssignProcessToJobObject(job.DangerousGetHandle(), process.Handle))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not assign the ownership host to the outer Job.");
    }

    internal static void SaturateOuterJob(SafeKernelHandle job)
    {
        var limits = new WindowsProcessNative.JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new WindowsProcessNative.JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = WindowsProcessNative.KILL_ON_JOB_CLOSE | 0x00000008,
                ActiveProcessLimit = 1,
            },
        };
        if (!WindowsProcessNative.SetInformationJobObject(
                job,
                WindowsProcessNative.JobObjectExtendedLimitInformation,
                ref limits,
                (uint)Marshal.SizeOf<WindowsProcessNative.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not saturate the outer Job active-process limit.");
    }

    internal static void AssertInJob(int pid, SafeKernelHandle job)
    {
        var rawProcess = WindowsOwnershipNative.OpenProcess(0x1000, false, pid);
        if (rawProcess == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        using var process = new SafeKernelHandle(rawProcess);
        AssertInJob(process, job);
    }

    internal static void AssertInJob(SafeKernelHandle process, SafeKernelHandle job)
    {
        if (!WindowsOwnershipNative.IsProcessInJob(process, job, out var inJob))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        Assert.True(inJob, "The retained real root handle was not a member of the outer Job.");
    }

    internal static uint ActiveProcessCount(SafeKernelHandle job)
    {
        var accounting = new WindowsOwnershipNative.JOBOBJECT_BASIC_AND_IO_ACCOUNTING_INFORMATION();
        if (!WindowsOwnershipNative.QueryInformationJobObject(
                job,
                WindowsOwnershipNative.JobObjectBasicAccountingInformation,
                ref accounting,
                (uint)Marshal.SizeOf<WindowsOwnershipNative.JOBOBJECT_BASIC_AND_IO_ACCOUNTING_INFORMATION>(),
                IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return accounting.BasicInformation.ActiveProcesses;
    }

}

internal sealed class RetainedProcessSet
{
    private const uint Synchronize = 0x00100000;
    private const uint ProcessTerminate = 0x0001;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private readonly RetainedProcess[] _processes;
    private bool _disposed;

    private RetainedProcessSet(RetainedProcess[] processes) => _processes = processes;

    internal static RetainedProcessSet Open(IEnumerable<int> pids)
    {
        var retained = new List<RetainedProcess>();
        try
        {
            foreach (var pid in pids)
            {
                var raw = WindowsOwnershipNative.OpenProcess(
                    Synchronize | ProcessTerminate | ProcessQueryLimitedInformation,
                    false,
                    pid);
                if (raw == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not retain real process PID {pid} before host death.");
                retained.Add(new RetainedProcess(pid, new SafeKernelHandle(raw)));
            }
            return new RetainedProcessSet([.. retained]);
        }
        catch
        {
            foreach (var process in retained) process.Cleanup();
            throw;
        }
    }

    internal SafeKernelHandle HandleAt(int index) => _processes[index].Handle;

    internal void AssertAlive()
    {
        foreach (var process in _processes)
        {
            var result = WindowsProcessNative.WaitForSingleObject(process.Handle, 0);
            Assert.True(
                result == WindowsProcessNative.WAIT_TIMEOUT,
                $"Real process PID {process.Id} was not alive immediately before host termination (wait=0x{result:X8}).");
        }
    }

    internal void AssertExited()
    {
        foreach (var process in _processes)
        {
            var result = WindowsProcessNative.WaitForSingleObject(process.Handle, 10_000);
            Assert.True(
                result == WindowsProcessNative.WAIT_OBJECT_0,
                $"Retained process handle for PID {process.Id} did not signal exit after host death (wait=0x{result:X8}).");
        }
    }

    internal void Cleanup()
    {
        if (_disposed) return;
        foreach (var process in _processes) process.Cleanup();
        _disposed = true;
    }

    private sealed class RetainedProcess
    {
        internal RetainedProcess(int id, SafeKernelHandle handle)
        {
            Id = id;
            Handle = handle;
        }

        internal int Id { get; }

        internal SafeKernelHandle Handle { get; }

        internal void Cleanup()
        {
            if (Handle.IsClosed) return;
            try
            {
                if (WindowsProcessNative.WaitForSingleObject(Handle, 0) == WindowsProcessNative.WAIT_TIMEOUT)
                    WindowsOwnershipNative.TerminateProcess(Handle.DangerousGetHandle(), 0xC0000003);
                WindowsProcessNative.WaitForSingleObject(Handle, 5_000);
            }
            catch { }
            finally
            {
                Handle.Dispose();
            }
        }
    }
}

internal static class WindowsOwnershipNative
{
    internal const int JobObjectBasicAccountingInformation = 3;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsProcessInJob(SafeKernelHandle hProcess, SafeKernelHandle hJob, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool QueryInformationJobObject(
        SafeKernelHandle hJob,
        int jobObjectInformationClass,
        ref JOBOBJECT_BASIC_AND_IO_ACCOUNTING_INFORMATION lpJobObjectInformation,
        uint cbJobObjectInformationLength,
        IntPtr lpReturnLength);

    [StructLayout(LayoutKind.Sequential)]
    internal struct JOBOBJECT_BASIC_AND_IO_ACCOUNTING_INFORMATION
    {
        internal JOBOBJECT_BASIC_ACCOUNTING_INFORMATION BasicInformation;
        internal WindowsProcessNative.IO_COUNTERS IoInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct JOBOBJECT_BASIC_ACCOUNTING_INFORMATION
    {
        internal ulong TotalUserTime;
        internal ulong TotalKernelTime;
        internal ulong ThisPeriodTotalUserTime;
        internal ulong ThisPeriodTotalKernelTime;
        internal uint TotalPageFaultCount;
        internal uint TotalProcesses;
        internal uint ActiveProcesses;
        internal uint TotalTerminatedProcesses;
    }
}
