using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Mcp.Processes;
using Microsoft.Win32.SafeHandles;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace CreatorFlow.Test.Mcp;

[Collection("Mcp process lifecycle")]
public class WindowsOwnedProcessTests
{
    [Fact]
    public async Task Start_RealStdioServer_ProcessIdAndEchoUseOwnedStreams()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var options = await CreateServerOptionsAsync(unresponsive: false, ct);
        using var process = OwnedProcessFactory.Create(options);

        Assert.True(process.Id > 0);
        Assert.True(process.StandardInput.CanWrite);
        Assert.True(process.StandardOutput.CanRead);
        Assert.True(process.StandardError.CanRead);
        Assert.False(process.HasExited);

        var client = await CreateClientAsync(process, ct);
        try
        {
            var tools = await client.ListToolsAsync(cancellationToken: ct);
            var token = $"owned-{Guid.NewGuid():N}";
            var echo = await Assert.Single(tools, tool => tool.ProtocolTool.Name == "echo")
                .CallAsync(new Dictionary<string, object?> { ["text"] = token }, cancellationToken: ct);
            var processId = await Assert.Single(tools, tool => tool.ProtocolTool.Name == "process_id")
                .CallAsync(cancellationToken: ct);

            Assert.Equal(token, ReadSingleText(echo));
            Assert.Equal(process.Id.ToString(), ReadSingleText(processId));
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task KillTree_RealRootWithChild_TerminatesBothBeforeCleanup()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var options = await CreateServerOptionsAsync(unresponsive: true, ct);
        using var process = WindowsOwnedProcess.Start(options);
        var client = await CreateClientAsync(process, ct);
        try
        {
            var tools = await client.ListToolsAsync(cancellationToken: ct);
            var rootId = ReadSingleText(await Assert.Single(tools, tool => tool.ProtocolTool.Name == "process_id")
                .CallAsync(cancellationToken: ct));
            var childId = ReadSingleText(await Assert.Single(tools, tool => tool.ProtocolTool.Name == "context_value")
                .CallAsync(
                    new Dictionary<string, object?> { ["name"] = "CREATORFLOW_TEST_CHILD_PID" },
                    cancellationToken: ct));
            Assert.Equal(process.Id.ToString(), rootId);
            Assert.NotEqual(rootId, childId);
            Assert.True(int.TryParse(childId, out _));

            process.KillTree();

            Assert.True(process.WaitForExit(TimeSpan.FromSeconds(10)), "The owned root did not exit after KillTree.");
            Assert.True(process.HasExited);
            await AssertProcessExitedAsync(rootId, ct);
            await AssertProcessExitedAsync(childId, ct);
        }
        finally
        {
            await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
        }
    }

    [Fact]
    public async Task Start_ResumeAndTerminateFailures_CloseJobWithoutInfiniteWait()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var options = await CreateServerOptionsAsync(unresponsive: false, ct);
        var native = new ControlledNativeApi { FailResume = true, FailTermination = true };
        Task<WindowsOwnedProcess>? starting = null;
        string? rootId = null;
        try
        {
            starting = Task.Run(() => WindowsOwnedProcess.Start(options, native), ct);
            rootId = await native.ProcessCreated.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var completed = await Task.WhenAny(starting, Task.Delay(TimeSpan.FromSeconds(5), ct));

            Assert.True(completed == starting, "Start waited indefinitely after TerminateJobObject failed.");
            await Assert.ThrowsAsync<Win32Exception>(async () => await starting);
            Assert.Equal(0, native.WaitCallCount);
            await AssertProcessExitedAsync(rootId, ct);
        }
        finally
        {
            if (rootId is not null) await CleanupProcessTreeAsync(rootId);
            if (starting is not null)
            {
                try { await starting.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None); }
                catch { }
            }
        }
    }

    [Fact]
    public async Task Dispose_TerminateFailure_ClosesStreamsProcessAndJobWithoutWaiting()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var options = await CreateServerOptionsAsync(unresponsive: true, ct);
        var native = new ControlledNativeApi();
        WindowsOwnedProcess? process = null;
        McpClient? client = null;
        string? rootId = null;
        string? childId = null;
        try
        {
            process = WindowsOwnedProcess.Start(options, native);
            rootId = process.Id.ToString();
            client = await CreateClientAsync(process, ct);
            var tools = await client.ListToolsAsync(cancellationToken: ct);
            childId = ReadSingleText(await Assert.Single(tools, tool => tool.ProtocolTool.Name == "context_value")
                .CallAsync(
                    new Dictionary<string, object?> { ["name"] = "CREATORFLOW_TEST_CHILD_PID" },
                    cancellationToken: ct));
            native.FailTermination = true;

            var disposal = Task.Run(process.Dispose, ct);
            var completed = await Task.WhenAny(disposal, Task.Delay(TimeSpan.FromSeconds(5), ct));
            Assert.True(completed == disposal, "Dispose exceeded its outer watchdog after native termination failure.");
            await Assert.ThrowsAsync<Win32Exception>(async () => await disposal);

            Assert.Equal(0, native.WaitCallCount);
            await AssertNativeHandlesClosedAsync(process, ct);
            await AssertProcessExitedAsync(rootId, ct);
            await AssertProcessExitedAsync(childId, ct);
        }
        finally
        {
            if (rootId is not null) await CleanupProcessTreeAsync(rootId);
            if (childId is not null) await CleanupProcessTreeAsync(childId);
            if (client is not null)
            {
                try { await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None); }
                catch { }
            }
            if (process is not null)
            {
                native.FailTermination = false;
                try { process.Dispose(); }
                catch { }
            }
        }
    }

    [Fact]
    public async Task Start_ArgumentReportMode_RoundTripsExactArgvFromApplicationPathWithSpaces()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var serverOptions = await CreateServerOptionsAsync(unresponsive: false, ct);
        var sourceDirectory = Path.GetDirectoryName(serverOptions.Arguments![0])!;
        var destinationDirectory = Path.Combine(Path.GetTempPath(), "cf owned argv " + Guid.NewGuid().ToString("N"));
        var expected = new[]
        {
            "",
            "argument with spaces",
            "tab\tseparated",
            "literal \"quoted\" value",
            "a\\\"b",
            "a\\\\\"b",
            "trailing with spaces\\",
            "two trailing with spaces\\\\",
            "C:\\trailing\\",
            "&^><|",
        };
        WindowsOwnedProcess? process = null;
        try
        {
            CopyDirectory(sourceDirectory, destinationDirectory);
            var applicationPath = Path.Combine(destinationDirectory, "CreatorFlow.McpTestServer.exe");
            Assert.True(File.Exists(applicationPath), $"Missing test apphost '{applicationPath}'.");
            Assert.Contains(" ", applicationPath, StringComparison.Ordinal);
            var options = new StdioClientTransportOptions
            {
                Command = applicationPath,
                Arguments = ["--report-args", .. expected],
                WorkingDirectory = destinationDirectory,
                InheritEnvironmentVariables = false,
                EnvironmentVariables = StdioClientTransportOptions.GetDefaultEnvironmentVariables(),
            };
            process = WindowsOwnedProcess.Start(options);
            using var reader = new StreamReader(process.StandardOutput, Encoding.UTF8);
            var reading = reader.ReadLineAsync(ct).AsTask();
            var completed = await Task.WhenAny(reading, Task.Delay(TimeSpan.FromSeconds(10), ct));
            Assert.True(completed == reading, "The argument-reporting process exceeded its stdout watchdog.");
            var json = await reading;
            Assert.NotNull(json);

            var received = JsonSerializer.Deserialize<string[]>(json);
            Assert.Equal(expected, received);
            Assert.True(process.WaitForExit(TimeSpan.FromSeconds(10)), "The argument-reporting process did not exit.");
        }
        finally
        {
            if (process is not null) process.Dispose();
            if (Directory.Exists(destinationDirectory)) Directory.Delete(destinationDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task Start_HandleIsolation_InheritsOnlyStdioAndAllowsDelayedStderrDrain()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OwnershipHostFixture.StartAsync("handle-isolation", ct);
        await host.AllowRootStartAsync(ct);

        Assert.Equal("MCP_OK ownership-mcp-ok", await host.ReadMarkerAsync("MCP_OK", ct));
        Assert.Equal(
            "HANDLES secretRead=False secretWrite=False job=False control=True",
            await host.ReadMarkerAsync("HANDLES", ct));
        Assert.Equal("STDERR DELAYED_STDERR_OK", await host.ReadMarkerAsync("STDERR", ct));
        var published = await host.ReadMarkerAsync("PIDS", ct);
        var pids = await host.ReadTreePidsAsync(ct);
        var ownedRootId = await host.ReadOwnedRootIdAsync(ct);
        Assert.Equal($"PIDS {pids[0]} {pids[1]} {pids[2]}", published);
        Assert.Equal(3, pids.Distinct().Count());
        Assert.Equal(ownedRootId, pids[0]);

        var tree = host.Retain(pids);
        tree.AssertAlive();
        await host.TerminateWithTerminateProcessAsync(ct);
        tree.AssertExited();
    }

    private static async Task<StdioClientTransportOptions> CreateServerOptionsAsync(
        bool unresponsive,
        CancellationToken cancellationToken)
    {
        await using var fixture = new McpTransportFixture();
        var definition = await fixture.StartAsync(
            "stdio",
            enabled: true,
            cancellationToken,
            unresponsiveStdio: unresponsive);
        return SdkMcpClientSessionFactory.CreateStdioOptions(definition);
    }

    private static Task<McpClient> CreateClientAsync(IOwnedProcess process, CancellationToken cancellationToken) =>
        McpClient.CreateAsync(
            new StreamClientTransport(process.StandardInput, process.StandardOutput),
            cancellationToken: cancellationToken);

    private static string ReadSingleText(CallToolResult result) =>
        Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    private static async Task AssertProcessExitedAsync(string processId, CancellationToken cancellationToken)
    {
        var pid = int.Parse(processId, System.Globalization.CultureInfo.InvariantCulture);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (true)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited) return;
            }
            catch (ArgumentException)
            {
                return;
            }

            await Task.Delay(50, timeout.Token);
        }
    }

    private static async Task AssertNativeHandlesClosedAsync(
        WindowsOwnedProcess process,
        CancellationToken cancellationToken)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var stdioHandles = new[] { "_standardInputHandle", "_standardOutputHandle", "_standardErrorHandle" }
            .Select(name => Assert.IsType<SafeFileHandle>(
                typeof(WindowsOwnedProcess).GetField(name, flags)!.GetValue(process)))
            .ToArray();
        var processHandle = Assert.IsType<SafeKernelHandle>(
            typeof(WindowsOwnedProcess).GetField("_processHandle", flags)!.GetValue(process));
        var job = Assert.IsType<WindowsJobObject>(
            typeof(WindowsOwnedProcess).GetField("_job", flags)!.GetValue(process));
        var jobHandleField = typeof(WindowsJobObject).GetField("_handle", flags)!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (stdioHandles.Any(handle => !handle.IsClosed) ||
               !processHandle.IsClosed ||
               jobHandleField.GetValue(job) is not null)
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    private static async Task CleanupProcessTreeAsync(string processId)
    {
        if (!int.TryParse(processId, out var pid)) return;
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Backstop runs only after assertions and must not leave a failed fixture alive.
        }
    }

    private static void CopyDirectory(string sourceDirectory, string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);
        foreach (var directory in Directory.GetDirectories(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(
                destinationDirectory,
                Path.GetRelativePath(sourceDirectory, directory)));
        }
        foreach (var file in Directory.GetFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            File.Copy(
                file,
                Path.Combine(destinationDirectory, Path.GetRelativePath(sourceDirectory, file)),
                overwrite: true);
        }
    }

    private sealed class ControlledNativeApi : WindowsProcessNative.Api
    {
        private int _waitCallCount;

        internal TaskCompletionSource<string> ProcessCreated { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal bool FailResume { get; init; }

        internal bool FailTermination { get; set; }

        internal int WaitCallCount => _waitCallCount;

        internal override uint ResumeThread(SafeKernelHandle hThread)
        {
            ProcessCreated.TrySetResult(GetProcessIdOfThread(hThread).ToString());
            if (!FailResume) return base.ResumeThread(hThread);
            return uint.MaxValue;
        }

        internal override bool TerminateJobObject(SafeKernelHandle hJob, uint uExitCode)
        {
            if (!FailTermination) return base.TerminateJobObject(hJob, uExitCode);
            return false;
        }

        internal override uint WaitForSingleObject(SafeKernelHandle hHandle, uint dwMilliseconds)
        {
            Interlocked.Increment(ref _waitCallCount);
            return base.WaitForSingleObject(hHandle, dwMilliseconds);
        }

        [DllImport("kernel32.dll")]
        private static extern uint GetProcessIdOfThread(SafeKernelHandle hThread);
    }
}
