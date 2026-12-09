using System.Collections.Concurrent;
using System.Diagnostics;
using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Mcp.Processes;
using CreatorFlow.Core.Workspace;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace CreatorFlow.Test.Mcp;

[Collection("Mcp process lifecycle")]
public class McpLifecycleTests
{
    [Fact]
    public async Task Health_TestReloadAndDispose_TrackRuntimeInsteadOfEnabled()
    {
        await using var harness = new LifecycleHarness();
        harness.AddServer("alpha", "stdio", "echo");
        var ct = TestContext.Current.CancellationToken;
        var initial = harness.Manager.GetHealth("alpha");
        Assert.Equal(McpConnectionHealthStatus.Unknown, initial.Status);
        Assert.Null(initial.LastError);
        Assert.True(initial.LastTransitionUtc > DateTimeOffset.MinValue);
        var listStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseList = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Factory.SetListBehavior("alpha", async (session, cancellationToken) =>
        {
            listStarted.TrySetResult();
            await releaseList.Task.WaitAsync(cancellationToken);
            return session.Tools;
        });

        var pending = harness.Manager.TestConnectionAsync("alpha", ct);
        await listStarted.Task.WaitAsync(TimeSpan.FromSeconds(1), ct);
        var connecting = harness.Manager.GetHealth("alpha");
        Assert.Equal(McpConnectionHealthStatus.Connecting, connecting.Status);
        Assert.True(connecting.LastTransitionUtc >= initial.LastTransitionUtc);
        releaseList.SetResult();
        var result = await pending;

        Assert.Null(result.Error);
        var connected = harness.Manager.GetHealth("alpha");
        Assert.Equal(McpConnectionHealthStatus.Connected, connected.Status);
        Assert.Null(connected.LastError);
        var changed = harness.Store.GetRequired("alpha");
        changed.Command = "replacement-command";
        harness.Store.Save(changed);
        await harness.Manager.ReloadAsync(ct);
        Assert.Equal(McpConnectionHealthStatus.Unknown, harness.Manager.GetHealth("alpha").Status);
        harness.Store.SetEnabled("alpha", false);
        await harness.Manager.ReloadAsync(ct);
        Assert.Equal(McpConnectionHealthStatus.Disabled, harness.Manager.GetHealth("alpha").Status);

        await harness.Manager.DisposeAsync();
        Assert.Equal(McpConnectionHealthStatus.Disabled, harness.Manager.GetHealth("alpha").Status);
    }

    [Fact]
    public async Task Health_FailureThenSuccessAndDisabledDiscovery_AreObservable()
    {
        await using var harness = new LifecycleHarness();
        harness.AddServer("alpha", "http", "echo");
        var ct = TestContext.Current.CancellationToken;
        var initial = harness.Manager.GetHealth("alpha");
        harness.Factory.FailNextList("alpha", new InvalidOperationException("expected-health-failure"));

        var failure = await harness.Manager.TestConnectionAsync("alpha", ct);

        Assert.NotNull(failure.Error);
        var failed = harness.Manager.GetHealth("alpha");
        Assert.Equal(McpConnectionHealthStatus.Error, failed.Status);
        Assert.Contains("expected-health-failure", failed.LastError, StringComparison.Ordinal);
        Assert.True(failed.LastTransitionUtc >= initial.LastTransitionUtc);
        var success = await harness.Manager.TestConnectionAsync("alpha", ct);
        Assert.Null(success.Error);
        var connected = harness.Manager.GetHealth("alpha");
        Assert.Equal(McpConnectionHealthStatus.Connected, connected.Status);
        Assert.Null(connected.LastError);
        Assert.True(connected.LastTransitionUtc >= failed.LastTransitionUtc);
        harness.Store.SetEnabled("alpha", false);
        await harness.Manager.ReloadAsync(ct);

        var disabled = await harness.Manager.DiscoverAsync("alpha", ct);

        Assert.NotNull(disabled.Error);
        Assert.Equal(McpConnectionHealthStatus.Disabled, harness.Manager.GetHealth("alpha").Status);
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public async Task ReloadAsync_ConnectionReplacement_InvalidatesOldSnapshotAndReconnects(string transport)
    {
        await using var harness = new LifecycleHarness();
        harness.AddServer("alpha", transport, "echo");
        var ct = TestContext.Current.CancellationToken;
        var snapshot = await harness.CreateSnapshotAsync(ct);
        var oldSession = harness.Factory.Sessions("alpha").Single();
        var replacement = harness.Store.GetRequired("alpha");
        if (transport == "stdio") replacement.Command = "replacement-command";
        else replacement.Url = "https://replacement.example/mcp";
        harness.Store.Save(replacement);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await InvokeAsync(snapshot, "alpha", "echo", cancellationToken: ct));
        Assert.Equal(0, oldSession.Client.CallCount);

        await harness.Manager.ReloadAsync(ct);
        await harness.Manager.ReloadAsync(ct);

        Assert.Equal(1, oldSession.DisposeCount);
        Assert.Equal(1, harness.Factory.ConnectCount("alpha"));
        var reconnected = await harness.CreateSnapshotAsync(ct);
        Assert.Equal(2, harness.Factory.ConnectCount("alpha"));
        Assert.Equal("alpha:2", ReadText(await InvokeAsync(reconnected, "alpha", "echo", cancellationToken: ct)));
        Assert.Equal(0, oldSession.Client.CallCount);
    }

    [Theory]
    [InlineData("stdio", "disable")]
    [InlineData("stdio", "delete")]
    [InlineData("http", "disable")]
    [InlineData("http", "delete")]
    public async Task ReloadAsync_DisableOrDelete_InvalidatesRunAndDisposesState(string transport, string mutation)
    {
        await using var harness = new LifecycleHarness();
        harness.AddServer("alpha", transport, "echo");
        var ct = TestContext.Current.CancellationToken;
        var snapshot = await harness.CreateSnapshotAsync(ct);
        var oldSession = harness.Factory.Sessions("alpha").Single();
        var original = harness.Store.GetRequired("alpha");
        if (mutation == "disable") harness.Store.SetEnabled("alpha", false);
        else harness.Store.Delete("alpha");

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await InvokeAsync(snapshot, "alpha", "echo", cancellationToken: ct));
        Assert.Equal(0, oldSession.Client.CallCount);

        await harness.Manager.ReloadAsync(ct);
        await harness.Manager.ReloadAsync(ct);

        Assert.Equal(1, oldSession.DisposeCount);
        Assert.Equal(1, harness.Factory.ConnectCount("alpha"));
        if (mutation == "disable") harness.Store.SetEnabled("alpha", true);
        else harness.Store.Save(original);
        var restored = await harness.CreateSnapshotAsync(ct);
        Assert.Equal(2, harness.Factory.ConnectCount("alpha"));
        Assert.Single(restored.Tools);
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public async Task ReloadAsync_ToolPreferenceChanges_DoNotReconnect(string transport)
    {
        await using var harness = new LifecycleHarness();
        harness.AddServer("alpha", transport, "echo");
        var ct = TestContext.Current.CancellationToken;
        var snapshot = await harness.CreateSnapshotAsync(ct);
        var session = harness.Factory.Sessions("alpha").Single();
        const string exposedId = "mcp__alpha__echo";

        harness.Store.SetToolEnabled("alpha", exposedId, false);
        await harness.Manager.ReloadAsync(ct);

        Assert.Equal(1, harness.Factory.ConnectCount("alpha"));
        Assert.Equal(0, session.DisposeCount);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await InvokeAsync(snapshot, "alpha", "echo", cancellationToken: ct));

        harness.Store.SetToolEnabled("alpha", exposedId, true);
        await harness.Manager.ReloadAsync(ct);
        await harness.Manager.ReloadAsync(ct);

        Assert.Equal(1, harness.Factory.ConnectCount("alpha"));
        Assert.Equal(0, session.DisposeCount);
        Assert.Equal("alpha:1", ReadText(await InvokeAsync(snapshot, "alpha", "echo", cancellationToken: ct)));
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public async Task DisconnectAsync_InvalidatesSnapshotAndIsIdempotent(string transport)
    {
        await using var harness = new LifecycleHarness();
        harness.AddServer("alpha", transport, "echo");
        var ct = TestContext.Current.CancellationToken;
        var snapshot = await harness.CreateSnapshotAsync(ct);
        var oldSession = harness.Factory.Sessions("alpha").Single();

        await harness.Manager.DisconnectAsync("alpha", ct);
        await harness.Manager.DisconnectAsync("alpha", ct);

        Assert.Equal(1, oldSession.DisposeCount);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await InvokeAsync(snapshot, "alpha", "echo", cancellationToken: ct));
        Assert.Equal(0, oldSession.Client.CallCount);

        var reconnected = await harness.CreateSnapshotAsync(ct);
        Assert.Equal(2, harness.Factory.ConnectCount("alpha"));
        Assert.Equal("alpha:2", ReadText(await InvokeAsync(reconnected, "alpha", "echo", cancellationToken: ct)));
    }

    [Fact]
    public async Task DisconnectAsync_MissingServerIsNoOp()
    {
        await using var harness = new LifecycleHarness();
        var ct = TestContext.Current.CancellationToken;

        await harness.Manager.DisconnectAsync("missing", ct);
        await harness.Manager.DisconnectAsync("missing", ct);

        Assert.Equal(0, harness.Factory.ConnectCount("missing"));
    }

    [Fact]
    public async Task ReloadAsync_TransportChange_DisposesOldState()
    {
        await using var harness = new LifecycleHarness();
        harness.AddServer("alpha", "stdio", "echo");
        var ct = TestContext.Current.CancellationToken;
        var snapshot = await harness.CreateSnapshotAsync(ct);
        var oldSession = harness.Factory.Sessions("alpha").Single();
        var replacement = harness.Store.GetRequired("alpha");
        replacement.Transport = McpTransportType.StreamableHttp;
        replacement.Command = null;
        replacement.Arguments = null;
        replacement.WorkingDirectory = null;
        replacement.Environment = null;
        replacement.Url = "https://example.com/replaced";
        harness.Store.Save(replacement);

        await harness.Manager.ReloadAsync(ct);

        Assert.Equal(1, oldSession.DisposeCount);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await InvokeAsync(snapshot, "alpha", "echo", cancellationToken: ct));
        var reconnected = await harness.CreateSnapshotAsync(ct);
        Assert.Equal(2, harness.Factory.ConnectCount("alpha"));
        Assert.Single(reconnected.Tools);
    }

    [Fact]
    public async Task DisposeAsync_WaitsForInFlightReplacementCleanup()
    {
        await using var harness = new LifecycleHarness();
        harness.AddServer("alpha", "stdio", "echo");
        var ct = TestContext.Current.CancellationToken;
        _ = await harness.CreateSnapshotAsync(ct);
        var oldSession = harness.Factory.Sessions("alpha").Single();
        var disposeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Factory.SetDisposeBehavior("alpha", session =>
        {
            if (!ReferenceEquals(session, oldSession)) return ValueTask.CompletedTask;
            disposeStarted.TrySetResult();
            return new ValueTask(releaseDispose.Task);
        });
        var replacement = harness.Store.GetRequired("alpha");
        replacement.Command = "replacement-command";
        harness.Store.Save(replacement);
        var reconnect = harness.Manager.DiscoverAsync("alpha", ct);
        await disposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

        var disposal = harness.Manager.DisposeAsync().AsTask();
        await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        try
        {
            Assert.False(disposal.IsCompleted, "Manager disposal returned while replacement cleanup still owned the server gate.");
        }
        finally
        {
            releaseDispose.TrySetResult();
            await Task.WhenAll(reconnect, disposal).WaitAsync(TimeSpan.FromSeconds(2), ct);
        }
    }

    [Fact]
    public async Task DisposeAsync_UnresponsiveSessionUsesSharedShutdownDeadline()
    {
        await using var harness = new LifecycleHarness();
        harness.AddServer("alpha", "stdio", "echo");
        var ct = TestContext.Current.CancellationToken;
        _ = await harness.CreateSnapshotAsync(ct);
        var disposeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Factory.SetDisposeBehavior("alpha", _ =>
        {
            disposeStarted.TrySetResult();
            return new ValueTask(releaseDispose.Task);
        });

        var stopwatch = Stopwatch.StartNew();
        var disposal = harness.Manager.DisposeAsync().AsTask();
        await disposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        try
        {
            var completed = await Task.WhenAny(disposal, Task.Delay(TimeSpan.FromSeconds(15), ct));
            if (completed != disposal)
            {
                releaseDispose.TrySetResult();
                await disposal;
            }

            Assert.Same(disposal, completed);
            Assert.True(
                stopwatch.Elapsed <= TimeSpan.FromSeconds(12),
                $"Unresponsive disposal took {stopwatch.Elapsed.TotalSeconds:F2}s instead of using the shared 10s deadline.");
        }
        finally
        {
            releaseDispose.TrySetResult();
            if (!disposal.IsCompleted) await disposal;
        }
    }

    [Fact]
    public async Task DisposeAsync_DelayedFactorySession_TracksAndDisposesLateSessionExactlyOnce()
    {
        var factory = new DelayedSessionFactory();
        await using var harness = new LifecycleHarness(factory);
        harness.AddServer("alpha", "stdio", 1, "echo");
        var ct = TestContext.Current.CancellationToken;
        var discovery = harness.Manager.DiscoverAsync("alpha", ct);
        await factory.ConnectStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        var timedOut = await discovery.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.NotNull(timedOut.Error);
        var lateSession = new DisposableSession();

        var stopwatch = Stopwatch.StartNew();
        var disposal = harness.Manager.DisposeAsync().AsTask();
        await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        try
        {
            Assert.False(disposal.IsCompleted, "Manager disposal returned without tracking the delayed factory connection.");
            factory.Complete(lateSession);
            await disposal.WaitAsync(TimeSpan.FromSeconds(12), ct);
            Assert.Equal(1, lateSession.DisposeCount);
            Assert.True(
                stopwatch.Elapsed <= TimeSpan.FromSeconds(12),
                $"Late-session disposal took {stopwatch.Elapsed.TotalSeconds:F2}s instead of using the shared deadline.");
        }
        finally
        {
            factory.Complete(lateSession);
            await lateSession.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            if (!disposal.IsCompleted) await disposal;
        }
    }

    [Theory]
    [InlineData("factory")]
    [InlineData("manager")]
    public async Task NonCooperativeStdioInitialization_TimeoutKillsRootAndChildBeforeReturn(string owner)
    {
        var fixture = new McpTransportFixture();
        LifecycleHarness? harness = null;
        var pidFile = Path.Combine(Path.GetTempPath(), "cf-mcp-init-" + Guid.NewGuid().ToString("N") + ".json");
        string[] processIds = [];
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var definition = await fixture.StartAsync(
                "stdio",
                enabled: true,
                ct,
                nonCooperativeStdioInitialization: true);
            definition.ConnectTimeoutSeconds = 1;
            definition.Environment!["CREATORFLOW_TEST_PID_FILE"] = pidFile;
            var factory = new SdkMcpClientSessionFactory(NonCooperativeClientAsync);

            Task RunAsync() => owner == "factory"
                ? Assert.ThrowsAsync<TimeoutException>(async () => await factory.ConnectAsync(definition, ct))
                : RunManagerAsync();

            async Task RunManagerAsync()
            {
                harness = new LifecycleHarness(factory);
                harness.AddServer(definition, "echo");
                var result = await harness.Manager.DiscoverAsync("contract", ct);
                Assert.NotNull(result.Error);
                await harness.Manager.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(12), ct);
            }

            var operation = RunAsync();
            processIds = await ReadProcessIdsAsync(pidFile, ct);
            Assert.Equal(2, processIds.Length);
            Assert.NotEqual(processIds[0], processIds[1]);
            await operation.WaitAsync(TimeSpan.FromSeconds(15), ct);
            AssertProcessNotRunning(processIds[0]);
            AssertProcessNotRunning(processIds[1]);
        }
        finally
        {
            if (processIds.Length == 2)
            {
                await CleanupProcessTreeAsync(processIds[0]);
                await CleanupProcessTreeAsync(processIds[1]);
            }

            if (harness is not null) await harness.DisposeAsync();
            await fixture.DisposeAsync();
            if (File.Exists(pidFile)) File.Delete(pidFile);
        }
    }

    [Fact]
    public async Task ProcessExit_AbortBetweenStartAndPublication_KillsOwnedRootAndChildBeforeBackstopReturns()
    {
        var fixture = new McpTransportFixture();
        var pidFile = Path.Combine(Path.GetTempPath(), "cf-mcp-start-race-" + Guid.NewGuid().ToString("N") + ".json");
        using var releasePublication = new ManualResetEventSlim();
        var processStarted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        string[] processIds = [];
        DirectStdioClientTransport? transport = null;
        Task<ITransport>? connecting = null;
        Thread? abort = null;
        ITransport? connected = null;
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var definition = await fixture.StartAsync(
                "stdio",
                enabled: true,
                ct,
                nonCooperativeStdioInitialization: true);
            definition.Environment!["CREATORFLOW_TEST_PID_FILE"] = pidFile;
            transport = new DirectStdioClientTransport(
                SdkMcpClientSessionFactory.CreateStdioOptions(definition),
                process =>
                {
                    processStarted.TrySetResult(process.Id);
                    if (!releasePublication.Wait(TimeSpan.FromSeconds(20), ct))
                        throw new TimeoutException("The start/publication gate was not released.");
                });
            connecting = Task.Run(() => transport.ConnectAsync(ct), ct);
            var rootProcessId = (await processStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct)).ToString();
            processIds = await ReadProcessIdsAsync(pidFile, ct);
            Assert.Equal(rootProcessId, processIds[0]);
            Assert.NotEqual(processIds[0], processIds[1]);
            AssertProcessRunning(processIds[0]);
            AssertProcessRunning(processIds[1]);

            abort = new Thread(transport.Abort) { IsBackground = true, Name = "MCP start-race abort" };
            abort.Start();
            var schedulingLimit = Stopwatch.StartNew();
            while (abort.IsAlive && (abort.ThreadState & System.Threading.ThreadState.WaitSleepJoin) == 0)
            {
                Assert.True(
                    schedulingLimit.Elapsed <= TimeSpan.FromSeconds(5),
                    "Abort neither returned nor reached its lifecycle wait at the forced start/publication boundary.");
                Thread.Yield();
            }

            // On the broken implementation Abort has returned after observing null. A correct
            // implementation is instead waiting for this publication gate before it can clean up.
            releasePublication.Set();
            Assert.True(abort.Join(TimeSpan.FromSeconds(10)), "Process-exit abort exceeded its outer watchdog.");
            try
            {
                connected = await connecting.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            catch (ObjectDisposedException)
            {
                // Rejecting a connection whose abort won is valid; process cleanup is the contract.
            }

            AssertProcessNotRunning(processIds[0]);
            AssertProcessNotRunning(processIds[1]);
        }
        finally
        {
            releasePublication.Set();
            if (abort is not null) abort.Join(TimeSpan.FromSeconds(2));
            if (connecting is not null)
            {
                try { await connecting.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken); }
                catch { }
            }
            if (connected is IAsyncDisposable disposable) await disposable.DisposeAsync();
            transport?.Abort();
            foreach (var processId in processIds) await CleanupProcessTreeAsync(processId);
            await fixture.DisposeAsync();
            if (File.Exists(pidFile)) File.Delete(pidFile);
        }
    }

    [Fact]
    public async Task ProcessExit_GracefulDisposeFirst_AbortEscalatesAndWaitsForCleanup()
    {
        var fixture = new McpTransportFixture();
        DirectStdioClientTransport? transport = null;
        McpClient? client = null;
        Task? gracefulDispose = null;
        string? rootProcessId = null;
        string? childProcessId = null;
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var definition = await fixture.StartAsync("stdio", enabled: true, ct, unresponsiveStdio: true);
            transport = new DirectStdioClientTransport(SdkMcpClientSessionFactory.CreateStdioOptions(definition));
            client = await McpClient.CreateAsync(transport, cancellationToken: ct);
            var tools = await client.ListToolsAsync(cancellationToken: ct);
            rootProcessId = ReadText(await Assert.Single(tools, tool => tool.ProtocolTool.Name == "process_id")
                .CallAsync(cancellationToken: ct));
            childProcessId = ReadText(await Assert.Single(tools, tool => tool.ProtocolTool.Name == "context_value")
                .CallAsync(new Dictionary<string, object?> { ["name"] = "CREATORFLOW_TEST_CHILD_PID" }, cancellationToken: ct));
            AssertProcessRunning(rootProcessId);
            AssertProcessRunning(childProcessId);

            gracefulDispose = transport.DisposeAsync().AsTask();
            Assert.False(gracefulDispose.IsCompleted, "The unresponsive fixture should still own graceful cleanup.");
            transport.Abort();

            AssertProcessNotRunning(rootProcessId);
            AssertProcessNotRunning(childProcessId);
            await gracefulDispose.WaitAsync(TimeSpan.FromSeconds(2), ct);
        }
        finally
        {
            transport?.Abort();
            await CleanupProcessTreeAsync(rootProcessId);
            await CleanupProcessTreeAsync(childProcessId);
            if (gracefulDispose is not null)
            {
                try { await gracefulDispose.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken); }
                catch { }
            }
            if (client is not null) await client.DisposeAsync();
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task ProcessExit_RepeatedAbort_WaitsForSharedCleanupAtStartBoundary()
    {
        var fixture = new McpTransportFixture();
        var pidFile = Path.Combine(Path.GetTempPath(), "cf-mcp-two-aborts-" + Guid.NewGuid().ToString("N") + ".json");
        using var releasePublication = new ManualResetEventSlim();
        var processStarted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        string[] processIds = [];
        DirectStdioClientTransport? transport = null;
        Task<ITransport>? connecting = null;
        Thread? firstAbort = null;
        Thread? secondAbort = null;
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var definition = await fixture.StartAsync(
                "stdio",
                enabled: true,
                ct,
                nonCooperativeStdioInitialization: true);
            definition.Environment!["CREATORFLOW_TEST_PID_FILE"] = pidFile;
            transport = new DirectStdioClientTransport(
                SdkMcpClientSessionFactory.CreateStdioOptions(definition),
                process =>
                {
                    processStarted.TrySetResult(process.Id);
                    if (!releasePublication.Wait(TimeSpan.FromSeconds(20), ct))
                        throw new TimeoutException("The start/publication gate was not released.");
                });
            connecting = Task.Run(() => transport.ConnectAsync(ct), ct);
            _ = await processStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            processIds = await ReadProcessIdsAsync(pidFile, ct);
            AssertProcessRunning(processIds[0]);
            AssertProcessRunning(processIds[1]);

            firstAbort = new Thread(transport.Abort) { IsBackground = true, Name = "MCP first abort" };
            firstAbort.Start();
            var firstSchedulingLimit = Stopwatch.StartNew();
            while (firstAbort.IsAlive && (firstAbort.ThreadState & System.Threading.ThreadState.WaitSleepJoin) == 0)
            {
                Assert.True(firstSchedulingLimit.Elapsed <= TimeSpan.FromSeconds(5), "First Abort did not reach its cleanup wait.");
                Thread.Yield();
            }

            secondAbort = new Thread(transport.Abort) { IsBackground = true, Name = "MCP second abort" };
            secondAbort.Start();
            var secondSchedulingLimit = Stopwatch.StartNew();
            while (secondAbort.IsAlive && (secondAbort.ThreadState & System.Threading.ThreadState.WaitSleepJoin) == 0)
            {
                Assert.True(secondSchedulingLimit.Elapsed <= TimeSpan.FromSeconds(5), "Second Abort neither returned nor joined cleanup.");
                Thread.Yield();
            }
            var secondReturnedWithLiveProcess = !secondAbort.IsAlive && IsProcessRunning(processIds[0]);

            releasePublication.Set();
            Assert.True(firstAbort.Join(TimeSpan.FromSeconds(10)), "First Abort did not finish shared cleanup.");
            Assert.True(secondAbort.Join(TimeSpan.FromSeconds(10)), "Second Abort did not finish shared cleanup.");
            try { _ = await connecting.WaitAsync(TimeSpan.FromSeconds(5), ct); }
            catch (ObjectDisposedException) { }

            Assert.False(
                secondReturnedWithLiveProcess,
                "A repeated Abort returned while the first Abort still owned a live pre-publication process.");
            AssertProcessNotRunning(processIds[0]);
            AssertProcessNotRunning(processIds[1]);
        }
        finally
        {
            releasePublication.Set();
            if (firstAbort is not null) firstAbort.Join(TimeSpan.FromSeconds(2));
            if (secondAbort is not null) secondAbort.Join(TimeSpan.FromSeconds(2));
            if (connecting is not null)
            {
                try { await connecting.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken); }
                catch { }
            }
            transport?.Abort();
            foreach (var processId in processIds) await CleanupProcessTreeAsync(processId);
            await fixture.DisposeAsync();
            if (File.Exists(pidFile)) File.Delete(pidFile);
        }
    }

    [Theory]
    [InlineData("kill", "Injected KillTree failure.", 0)]
    [InlineData("wait-false", "The owned process did not exit after KillTree.", 1)]
    [InlineData("wait-exception", "Injected WaitForExit failure.", 1)]
    public async Task OwnedProcessCleanupFailure_FaultsCompletionWithoutDisposeOrUntrack(
        string failureMode,
        string expectedError,
        int expectedWaitCount)
    {
        var process = new FailingOwnedProcess(failureMode);
        var transport = new DirectStdioClientTransport(
            new StdioClientTransportOptions
            {
                Command = "unused",
                ShutdownTimeout = TimeSpan.FromSeconds(1),
            },
            createProcess: _ => process);
        var disposedCount = 0;
        transport.Disposed += _ => disposedCount++;
        _ = await transport.ConnectAsync(TestContext.Current.CancellationToken);
        var cancelled = new CancellationToken(canceled: true);

        var cleanup = transport.DisposeAsync(cancelled).AsTask();
        var error = await Assert.ThrowsAsync<IOException>(
            () => cleanup.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));

        Assert.Equal(expectedError, error.Message);
        Assert.True(cleanup.IsFaulted);
        Assert.Equal(1, process.KillCallCount);
        Assert.Equal(expectedWaitCount, process.WaitCallCount);
        Assert.Equal(0, process.DisposeCallCount);
        Assert.Equal(0, disposedCount);

        var repeated = transport.DisposeAsync(cancelled).AsTask();
        var repeatedError = await Assert.ThrowsAsync<IOException>(
            () => repeated.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        Assert.Equal(expectedError, repeatedError.Message);
        Assert.Equal(1, process.KillCallCount);
        Assert.Equal(expectedWaitCount, process.WaitCallCount);
        Assert.Equal(0, process.DisposeCallCount);
        Assert.Equal(0, disposedCount);
    }

    [Fact]
    public async Task Abort_BlockedFinalWait_ReturnsWithinTimeoutWithoutSuccess()
    {
        using var releaseWait = new ManualResetEventSlim();
        var process = new FailingOwnedProcess("wait-false", releaseWait);
        var transport = new DirectStdioClientTransport(
            new StdioClientTransportOptions
            {
                Command = "unused",
                ShutdownTimeout = TimeSpan.FromSeconds(1),
            },
            createProcess: _ => process);
        var disposedCount = 0;
        transport.Disposed += _ => disposedCount++;
        _ = await transport.ConnectAsync(TestContext.Current.CancellationToken);
        var abortTimeout = TimeSpan.FromMilliseconds(150);
        Task<TimeSpan>? abort = null;
        Task? cleanup = null;
        try
        {
            abort = Task.Run(() =>
            {
                var stopwatch = Stopwatch.StartNew();
                transport.Abort(abortTimeout);
                return stopwatch.Elapsed;
            });
            var watchdog = Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            var completed = await Task.WhenAny(abort, watchdog);

            Assert.True(completed == abort, "Abort remained blocked inside the final process wait outside its watchdog.");
            var elapsed = await abort;
            Assert.True(
                elapsed >= TimeSpan.FromMilliseconds(75),
                $"Abort returned before applying its remaining-time wait: {elapsed.TotalMilliseconds:F0}ms.");
            Assert.True(
                elapsed < TimeSpan.FromSeconds(2),
                $"Abort exceeded its outer bound: {elapsed.TotalMilliseconds:F0}ms.");
            await process.FinalWaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            cleanup = transport.DisposeAsync(new CancellationToken(canceled: true)).AsTask();
            Assert.False(cleanup.IsCompleted, "Abort reported bounded cleanup as complete while the process wait remained blocked.");
            Assert.Equal(0, process.DisposeCallCount);
            Assert.Equal(0, disposedCount);

            releaseWait.Set();
            var error = await Assert.ThrowsAsync<IOException>(
                () => cleanup.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
            Assert.Equal("The owned process did not exit after KillTree.", error.Message);
            Assert.True(cleanup.IsFaulted);
            Assert.Equal(0, process.DisposeCallCount);
            Assert.Equal(0, disposedCount);
        }
        finally
        {
            releaseWait.Set();
            if (cleanup is not null)
            {
                try { await cleanup.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None); }
                catch { }
            }
            if (abort is not null)
            {
                try { await abort.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None); }
                catch { }
            }
        }
    }

    [Fact]
    public async Task ConnectFailure_CleanupFailure_PreservesOriginalAndSharedCleanupFault()
    {
        var process = new FailingOwnedProcess("wait-false");
        var transport = new DirectStdioClientTransport(
            new StdioClientTransportOptions
            {
                Command = "unused",
                ShutdownTimeout = TimeSpan.FromSeconds(1),
            },
            processStarted: _ => throw new InvalidOperationException("Injected start failure."),
            createProcess: _ => process);
        var disposedCount = 0;
        transport.Disposed += _ => disposedCount++;

        var connecting = transport.ConnectAsync(TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => connecting.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));

        Assert.Equal("Injected start failure.", error.Message);
        Assert.True(connecting.IsFaulted);
        var cleanup = transport.DisposeAsync(new CancellationToken(canceled: true)).AsTask();
        var cleanupError = await Assert.ThrowsAsync<IOException>(
            () => cleanup.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        Assert.Equal("The owned process did not exit after KillTree.", cleanupError.Message);
        Assert.True(cleanup.IsFaulted);
        Assert.Equal(1, process.KillCallCount);
        Assert.Equal(1, process.WaitCallCount);
        Assert.Equal(0, process.DisposeCallCount);
        Assert.Equal(0, disposedCount);
    }

    [Fact]
    public async Task ProcessExit_CancelledFactoryDisposeDuringStart_DoesNotUntrackLiveProcess()
    {
        var fixture = new McpTransportFixture();
        var pidFile = Path.Combine(Path.GetTempPath(), "cf-mcp-cancelled-start-" + Guid.NewGuid().ToString("N") + ".json");
        using var releasePublication = new ManualResetEventSlim();
        using var allowAbort = new ManualResetEventSlim();
        var processStarted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposedBeforePublication = false;
        var factory = new RealGatedStdioFactory(
            releasePublication,
            processStarted,
            connectFinished,
            allowAbort,
            transportTracked: transport => transport.Disposed += _ =>
            {
                if (!releasePublication.IsSet) disposedBeforePublication = true;
                disposed.TrySetResult();
            });
        LifecycleHarness? harness = null;
        var automationRoot = Path.Combine(Path.GetTempPath(), "cf-mcp-cancel-start-" + Guid.NewGuid().ToString("N"));
        var automation = new AutomationManager(new ProjectStore(automationRoot), new BlockingChatClient());
        string[] processIds = [];
        Task? interactive = null;
        Task? backstop = null;
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var definition = await fixture.StartAsync(
                "stdio",
                enabled: true,
                ct,
                nonCooperativeStdioInitialization: true);
            definition.ConnectTimeoutSeconds = 30;
            definition.Environment!["CREATORFLOW_TEST_PID_FILE"] = pidFile;
            harness = new LifecycleHarness(factory);
            harness.AddServer(definition, "echo");
            interactive = Task.Run(
                () => harness.Gateway.CreateInteractiveSnapshotAsync(
                    harness.Files,
                    "session-cancelled-start",
                    CancellationToken.None),
                ct);
            _ = await processStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            processIds = await ReadProcessIdsAsync(pidFile, ct);
            AssertProcessRunning(processIds[0]);
            AssertProcessRunning(processIds[1]);
            var coordinator = new McpShutdownCoordinator(automation, harness.Manager);

            backstop = Task.Run(() => coordinator.ShutdownAtProcessExit(TimeSpan.FromMilliseconds(100)), ct);
            await factory.AbortStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            var disposeUntracked = await Task.WhenAny(disposed.Task, Task.Delay(TimeSpan.FromMilliseconds(500), ct)) == disposed.Task;
            var backstopReturnedBeforePublication = false;
            if (disposeUntracked)
            {
                // The broken implementation has now removed the transport from the real factory.
                // Let its process-exit snapshot run and finish before allowing late publication.
                allowAbort.Set();
                await backstop.WaitAsync(TimeSpan.FromSeconds(5), ct);
                backstopReturnedBeforePublication = true;
            }
            else
            {
                // A correct implementation still owns the unpublished start. Release it so the
                // same test can complete without treating the ownership wait as a deadlock.
                releasePublication.Set();
                allowAbort.Set();
                await backstop.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }

            var leakedUntrackedProcess = backstopReturnedBeforePublication &&
                disposedBeforePublication && IsProcessRunning(processIds[0]);
            Assert.False(
                leakedUntrackedProcess,
                "Process exit returned after cancelled Dispose untracked a live pre-publication process.");
            Assert.False(disposedBeforePublication, "Cancelled Dispose published Disposed before resolving start ownership.");
            releasePublication.Set();
            allowAbort.Set();
            await connectFinished.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            await disposed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            AssertProcessNotRunning(processIds[0]);
            AssertProcessNotRunning(processIds[1]);
        }
        finally
        {
            releasePublication.Set();
            allowAbort.Set();
            if (backstop is not null)
            {
                try { await backstop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); } catch { }
            }
            foreach (var processId in processIds) await CleanupProcessTreeAsync(processId);
            if (interactive is not null)
            {
                try { await interactive.WaitAsync(TimeSpan.FromSeconds(12), TestContext.Current.CancellationToken); } catch { }
            }
            if (harness is not null) await harness.DisposeAsync();
            await automation.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await fixture.DisposeAsync();
            if (File.Exists(pidFile)) File.Delete(pidFile);
            if (Directory.Exists(automationRoot)) Directory.Delete(automationRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessExit_StartAbortWait_IsBoundedWithoutAbandoningStartup()
    {
        var fixture = new McpTransportFixture();
        var pidFile = Path.Combine(Path.GetTempPath(), "cf-mcp-abort-watchdog-" + Guid.NewGuid().ToString("N") + ".json");
        using var releasePublication = new ManualResetEventSlim();
        using var allowDispose = new ManualResetEventSlim();
        var processStarted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new RealGatedStdioFactory(
            releasePublication,
            processStarted,
            connectFinished,
            disposeStarted: () =>
            {
                if (!allowDispose.Wait(TimeSpan.FromSeconds(20)))
                    throw new TimeoutException("The process-exit dispose callback was not released.");
            },
            transportTracked: transport => transport.Disposed += _ => disposed.TrySetResult());
        LifecycleHarness? harness = null;
        var automationRoot = Path.Combine(Path.GetTempPath(), "cf-mcp-abort-watchdog-" + Guid.NewGuid().ToString("N"));
        var automation = new AutomationManager(new ProjectStore(automationRoot), new BlockingChatClient());
        string[] processIds = [];
        Task? interactive = null;
        Thread? backstop = null;
        Exception? backstopError = null;
        var backstopElapsed = TimeSpan.Zero;
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var definition = await fixture.StartAsync(
                "stdio",
                enabled: true,
                ct,
                nonCooperativeStdioInitialization: true);
            definition.ConnectTimeoutSeconds = 30;
            definition.Environment!["CREATORFLOW_TEST_PID_FILE"] = pidFile;
            harness = new LifecycleHarness(factory);
            harness.AddServer(definition, "echo");
            interactive = Task.Run(
                () => harness.Gateway.CreateInteractiveSnapshotAsync(
                    harness.Files,
                    "session-abort-watchdog",
                    CancellationToken.None),
                ct);
            _ = await processStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            processIds = await ReadProcessIdsAsync(pidFile, ct);
            AssertProcessRunning(processIds[0]);
            AssertProcessRunning(processIds[1]);
            var coordinator = new McpShutdownCoordinator(automation, harness.Manager);

            backstop = new Thread(() =>
            {
                var stopwatch = Stopwatch.StartNew();
                try { coordinator.ShutdownAtProcessExit(TimeSpan.FromMilliseconds(100)); }
                catch (Exception error) { backstopError = error; }
                finally
                {
                    stopwatch.Stop();
                    backstopElapsed = stopwatch.Elapsed;
                }
            })
            { IsBackground = true, Name = "MCP bounded process-exit abort" };
            backstop.Start();
            await factory.AbortStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

            var returned = backstop.Join(TimeSpan.FromSeconds(2));
            Assert.True(returned, "Process-exit Abort remained blocked on the start gate outside the coordinator watchdog.");
            Assert.True(backstopElapsed < TimeSpan.FromSeconds(2), $"Process exit waited {backstopElapsed}.");
            if (backstopError is not null) throw backstopError;

            releasePublication.Set();
            allowDispose.Set();
            Assert.True(backstop.Join(TimeSpan.FromSeconds(5)), "Released startup did not finish process-exit cleanup.");
            await connectFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await disposed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            AssertProcessNotRunning(processIds[0]);
            AssertProcessNotRunning(processIds[1]);
        }
        finally
        {
            releasePublication.Set();
            allowDispose.Set();
            if (backstop is not null) backstop.Join(TimeSpan.FromSeconds(5));
            foreach (var processId in processIds) await CleanupProcessTreeAsync(processId);
            if (interactive is not null)
            {
                try { await interactive.WaitAsync(TimeSpan.FromSeconds(12), TestContext.Current.CancellationToken); } catch { }
            }
            if (harness is not null) await harness.DisposeAsync();
            await automation.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await fixture.DisposeAsync();
            if (File.Exists(pidFile)) File.Delete(pidFile);
            if (Directory.Exists(automationRoot)) Directory.Delete(automationRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessExit_BlockedAutomation_KillsOwnedRootAndChildBeforeBackstopReturns()
    {
        var fixture = new McpTransportFixture();
        var harness = new LifecycleHarness(new SdkMcpClientSessionFactory());
        var automationRoot = Path.Combine(Path.GetTempPath(), "cf-mcp-exit-automation-" + Guid.NewGuid().ToString("N"));
        var projects = new ProjectStore(automationRoot);
        var chat = new BlockingChatClient();
        var automation = new AutomationManager(projects, chat);
        string? rootProcessId = null;
        string? childProcessId = null;
        Task? run = null;
        McpShutdownCoordinator? coordinator = null;
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var definition = await fixture.StartAsync("stdio", enabled: true, ct, unresponsiveStdio: true);
            harness.AddServer(definition, "process_id", "context_value");
            var snapshot = await harness.CreateSnapshotAsync(ct);
            rootProcessId = ReadText(await InvokeAsync(snapshot, "contract", "process_id", cancellationToken: ct));
            childProcessId = ReadText(await InvokeAsync(
                snapshot,
                "contract",
                "context_value",
                new AIFunctionArguments { ["name"] = "CREATORFLOW_TEST_CHILD_PID" },
                ct));
            Assert.NotEqual(rootProcessId, childProcessId);
            var automationDefinition = await SeedAutomationAsync(projects, "demo");
            run = automation.RunNowAsync(automationDefinition);
            await chat.FirstCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            coordinator = new McpShutdownCoordinator(automation, harness.Manager);

            coordinator.ShutdownAtProcessExit(TimeSpan.FromMilliseconds(50));

            AssertProcessNotRunning(rootProcessId);
            AssertProcessNotRunning(childProcessId);
        }
        finally
        {
            chat.ReleaseFirstCall();
            if (coordinator is not null)
                await coordinator.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            if (run is not null)
                await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await automation.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await CleanupProcessTreeAsync(rootProcessId);
            await CleanupProcessTreeAsync(childProcessId);
            await harness.DisposeAsync();
            await fixture.DisposeAsync();
            if (Directory.Exists(automationRoot)) Directory.Delete(automationRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessExit_NonCooperativeInteractiveConnect_KillsOwnedRootAndChildBeforeBackstopReturns()
    {
        var fixture = new McpTransportFixture();
        LifecycleHarness? harness = null;
        var automationRoot = Path.Combine(Path.GetTempPath(), "cf-mcp-exit-connect-" + Guid.NewGuid().ToString("N"));
        var automation = new AutomationManager(new ProjectStore(automationRoot), new BlockingChatClient());
        var pidFile = Path.Combine(Path.GetTempPath(), "cf-mcp-exit-" + Guid.NewGuid().ToString("N") + ".json");
        string[] processIds = [];
        McpShutdownCoordinator? coordinator = null;
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var definition = await fixture.StartAsync(
                "stdio",
                enabled: true,
                ct,
                nonCooperativeStdioInitialization: true);
            definition.ConnectTimeoutSeconds = 1;
            definition.Environment!["CREATORFLOW_TEST_PID_FILE"] = pidFile;
            var factory = new SdkMcpClientSessionFactory(NonCooperativeClientAsync);
            harness = new LifecycleHarness(factory);
            harness.AddServer(definition, "echo");
            var interactive = harness.Gateway.CreateInteractiveSnapshotAsync(
                harness.Files,
                "session-1",
                CancellationToken.None);
            processIds = await ReadProcessIdsAsync(pidFile, ct);
            Assert.Equal(2, processIds.Length);
            coordinator = new McpShutdownCoordinator(automation, harness.Manager);

            coordinator.ShutdownAtProcessExit(TimeSpan.FromMilliseconds(50));

            AssertProcessNotRunning(processIds[0]);
            AssertProcessNotRunning(processIds[1]);
            await interactive.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            if (coordinator is not null)
                await coordinator.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            foreach (var processId in processIds) await CleanupProcessTreeAsync(processId);
            if (harness is not null) await harness.DisposeAsync();
            await automation.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await fixture.DisposeAsync();
            if (File.Exists(pidFile)) File.Delete(pidFile);
            if (Directory.Exists(automationRoot)) Directory.Delete(automationRoot, recursive: true);
        }
    }

    [Fact]
    public async Task DiscoveryFailure_EvictsOnlyFailedSessionAndRecovers()
    {
        await using var harness = new LifecycleHarness();
        harness.AddServer("bad", "stdio", "echo");
        harness.AddServer("good", "stdio", "echo");
        harness.Factory.FailNextList("bad", new InvalidOperationException("terminal discovery failure"));
        var ct = TestContext.Current.CancellationToken;

        var degraded = await harness.CreateSnapshotAsync(ct);

        Assert.Equal("mcp__good__echo", Assert.Single(degraded.Tools).Name);
        Assert.Equal(1, harness.Factory.Sessions("bad").Single().DisposeCount);
        Assert.Equal(0, harness.Factory.Sessions("good").Single().DisposeCount);

        var recovered = await harness.CreateSnapshotAsync(ct);

        Assert.Equal(
            ["mcp__bad__echo", "mcp__good__echo"],
            recovered.Tools.Select(tool => tool.Name));
        Assert.Equal(2, harness.Factory.ConnectCount("bad"));
        Assert.Equal(1, harness.Factory.ConnectCount("good"));
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public async Task DiscoveryHealthTimeout_BoundsListAndDisposesSession(string transport)
    {
        await using var harness = new LifecycleHarness();
        harness.AddServer("alpha", transport, 1, "echo");
        harness.Factory.SetListBehavior("alpha", async (session, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return session.Tools;
        });
        var ct = TestContext.Current.CancellationToken;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var pending = harness.Manager.DiscoverAsync("alpha", operation.Token);
        var completed = await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(4), ct));
        if (completed != pending)
        {
            operation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        }

        Assert.Same(pending, completed);
        var result = await pending;
        Assert.NotNull(result.Error);
        Assert.Contains("1", result.Error, StringComparison.Ordinal);
        Assert.Equal(1, harness.Factory.Sessions("alpha").Single().DisposeCount);
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public async Task DiscoveryCancellation_ReleasesLifecycleAndEvictsCancelledSession(string transport)
    {
        await using var harness = new LifecycleHarness();
        harness.AddServer("alpha", transport, "echo");
        harness.Factory.SetListBehavior("alpha", async (session, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return session.Tools;
        });
        var ct = TestContext.Current.CancellationToken;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        operation.CancelAfter(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await harness.Manager.DiscoverAsync("alpha", operation.Token));

        Assert.Equal(1, harness.Factory.Sessions("alpha").Single().DisposeCount);
        harness.Factory.ClearListBehavior("alpha");
        var recovered = await harness.Manager.DiscoverAsync("alpha", ct);
        Assert.Null(recovered.Error);
        Assert.Equal(2, harness.Factory.ConnectCount("alpha"));
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public async Task PolicyTimeout_RealTransport_DoesNotPoisonSession(string transport)
    {
        var fixture = new McpTransportFixture();
        var harness = new LifecycleHarness(new SdkMcpClientSessionFactory());
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var definition = await fixture.StartAsync(transport, enabled: true, ct);
            definition.CallTimeoutSeconds = 1;
            harness.AddServer(definition, "wait", "echo");
            var snapshot = await harness.CreateSnapshotAsync(ct);

            await Assert.ThrowsAsync<TimeoutException>(async () =>
                await InvokeAsync(snapshot, "contract", "wait", new AIFunctionArguments
                {
                    ["milliseconds"] = 5_000,
                }, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(8), ct));

            Assert.Equal("still-alive", ReadText(await InvokeAsync(
                snapshot,
                "contract",
                "echo",
                new AIFunctionArguments { ["text"] = "still-alive" },
                ct)));
        }
        finally
        {
            await harness.DisposeAsync();
            await fixture.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public async Task PolicyCancellation_RealTransport_DoesNotPoisonSession(string transport)
    {
        var fixture = new McpTransportFixture();
        var harness = new LifecycleHarness(new SdkMcpClientSessionFactory());
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var definition = await fixture.StartAsync(transport, enabled: true, ct);
            harness.AddServer(definition, "wait", "echo");
            var snapshot = await harness.CreateSnapshotAsync(ct);
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            operation.CancelAfter(TimeSpan.FromMilliseconds(100));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await InvokeAsync(snapshot, "contract", "wait", new AIFunctionArguments
                {
                    ["milliseconds"] = 60_000,
                }, operation.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(8), ct));

            Assert.Equal("still-alive", ReadText(await InvokeAsync(
                snapshot,
                "contract",
                "echo",
                new AIFunctionArguments { ["text"] = "still-alive" },
                ct)));
        }
        finally
        {
            await harness.DisposeAsync();
            await fixture.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public async Task Disconnect_RealTransport_TerminatesOwnedServer(string transport)
    {
        var fixture = new McpTransportFixture();
        var harness = new LifecycleHarness(new SdkMcpClientSessionFactory());
        string? serverProcessId = null;
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var definition = await fixture.StartAsync(transport, enabled: true, ct);
            harness.AddServer(definition, "process_id", "disconnect");
            var snapshot = await harness.CreateSnapshotAsync(ct);
            serverProcessId = ReadText(await InvokeAsync(snapshot, "contract", "process_id", cancellationToken: ct));
            Assert.True(int.TryParse(serverProcessId, out _));

            var error = await Assert.ThrowsAnyAsync<Exception>(async () =>
                await InvokeAsync(snapshot, "contract", "disconnect", cancellationToken: ct)
                    .AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

            Assert.IsNotType<TimeoutException>(error);
            await AssertProcessExitedAsync(serverProcessId, ct);
        }
        finally
        {
            await CleanupProcessTreeAsync(serverProcessId);
            await harness.DisposeAsync();
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task StdioEnvironmentAndRepeatedDispose_LeaveNoOwnedRootOrChild()
    {
        const string configuredName = "CREATORFLOW_TEST_CONFIGURED_DUMMY";
        const string configuredValue = "configured-dummy-value";
        var parentName = "CREATORFLOW_TEST_PARENT_ONLY_" + Guid.NewGuid().ToString("N");
        const string parentValue = "parent-only-dummy-secret";
        var fixture = new McpTransportFixture();
        var harness = new LifecycleHarness(new SdkMcpClientSessionFactory());
        string? rootProcessId = null;
        string? childProcessId = null;
        Environment.SetEnvironmentVariable(parentName, parentValue);
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var definition = await fixture.StartAsync("stdio", enabled: true, ct, unresponsiveStdio: true);
            definition.Environment![configuredName] = configuredValue;
            harness.AddServer(definition, "process_id", "context_value");
            var snapshot = await harness.CreateSnapshotAsync(ct);

            Assert.Equal(configuredValue, ReadText(await InvokeAsync(
                snapshot,
                "contract",
                "context_value",
                new AIFunctionArguments { ["name"] = configuredName },
                ct)));
            Assert.Equal(string.Empty, ReadText(await InvokeAsync(
                snapshot,
                "contract",
                "context_value",
                new AIFunctionArguments { ["name"] = parentName },
                ct)));
            rootProcessId = ReadText(await InvokeAsync(snapshot, "contract", "process_id", cancellationToken: ct));
            childProcessId = ReadText(await InvokeAsync(
                snapshot,
                "contract",
                "context_value",
                new AIFunctionArguments { ["name"] = "CREATORFLOW_TEST_CHILD_PID" },
                ct));
            Assert.NotEqual(rootProcessId, childProcessId);

            var stopwatch = Stopwatch.StartNew();
            var first = harness.Manager.DisposeAsync().AsTask();
            var second = harness.Manager.DisposeAsync().AsTask();
            var repeatedDispose = Task.WhenAll(first, second);
            var completed = await Task.WhenAny(repeatedDispose, Task.Delay(TimeSpan.FromSeconds(20), ct));
            Assert.True(completed == repeatedDispose, "Repeated manager disposal exceeded the 20s outer watchdog.");
            await repeatedDispose;
            Assert.True(
                stopwatch.Elapsed <= TimeSpan.FromSeconds(12),
                $"Repeated disposal took {stopwatch.Elapsed.TotalSeconds:F2}s; the shared budget is 10s plus 2s scheduling tolerance.");
            await AssertProcessExitedAsync(rootProcessId, ct);
            await AssertProcessExitedAsync(childProcessId, ct);
        }
        finally
        {
            Environment.SetEnvironmentVariable(parentName, null);
            await CleanupProcessTreeAsync(rootProcessId);
            await CleanupProcessTreeAsync(childProcessId);
            await harness.DisposeAsync();
            await fixture.DisposeAsync();
        }
    }

    private static async Task<AutomationDefinition> SeedAutomationAsync(ProjectStore projects, string projectName)
    {
        _ = await projects.CreateProjectAsync(projectName);
        var files = projects.OpenProject(projectName);
        var owner = new AgentSession { Id = "owner-1", Title = "Owner" };
        await new AgentSessionStore(files).SaveAsync(owner);
        await files.MkdirAsync("skills", TestContext.Current.CancellationToken);
        await files.MkdirAsync("skills/skill-1", TestContext.Current.CancellationToken);
        await files.WriteJsonAsync("skills/skill-1/skill.json", new
        {
            id = "skill-1",
            name = "Shutdown skill",
            description = "Keeps automation active during process-exit cleanup",
            version = "1.0.0",
            tools = new[] { "get_canvas_summary" },
            defaultTask = "Wait",
        }, ct: TestContext.Current.CancellationToken);
        await files.WriteAsync(
            "skills/skill-1/instructions.md",
            "Wait for the test release.",
            ct: TestContext.Current.CancellationToken);
        var definition = new AutomationDefinition
        {
            Id = "automation-1",
            Name = "Blocked automation",
            OwnerSessionId = owner.Id,
            SkillId = "skill-1",
            Task = "Wait",
            ScheduleType = AutomationScheduleType.Once,
            AtUtc = DateTime.UtcNow.AddMinutes(5),
            NextRunUtc = DateTime.UtcNow.AddMinutes(5),
        };
        await new AutomationStore(files).SaveAsync(definition);
        return definition;
    }

    private static async Task<McpClient> NonCooperativeClientAsync(
        IClientTransport transport,
        CancellationToken cancellationToken)
    {
        _ = await transport.ConnectAsync(cancellationToken);
        await Task.Delay(Timeout.InfiniteTimeSpan);
        throw new InvalidOperationException("The non-cooperative test client completed unexpectedly.");
    }

    private static async Task<McpClient> SignallingNonCooperativeClientAsync(
        IClientTransport transport,
        CancellationToken cancellationToken,
        TaskCompletionSource connectFinished)
    {
        try
        {
            _ = await transport.ConnectAsync(cancellationToken);
        }
        finally
        {
            connectFinished.TrySetResult();
        }
        await Task.Delay(Timeout.InfiniteTimeSpan);
        throw new InvalidOperationException("The non-cooperative test client completed unexpectedly.");
    }

    private static async Task<string[]> ReadProcessIdsAsync(string path, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (true)
        {
            try
            {
                if (File.Exists(path))
                {
                    var lines = await File.ReadAllLinesAsync(path, timeout.Token);
                    if (lines.Length == 2 && lines.All(line => int.TryParse(line, out _))) return lines;
                }
            }
            catch (IOException)
            {
                // The fixture may still be publishing the two process ids.
            }

            await Task.Delay(50, timeout.Token);
        }
    }

    private static ValueTask<object?> InvokeAsync(
        McpToolSnapshot snapshot,
        string serverId,
        string originalName,
        AIFunctionArguments? arguments = null,
        CancellationToken cancellationToken = default)
    {
        var exposedId = McpToolNaming.Create(serverId, originalName);
        var tool = Assert.IsType<McpPolicyTool>(Assert.Single(snapshot.Tools, candidate => candidate.Name == exposedId));
        return tool.InvokeAsync(arguments ?? new AIFunctionArguments(), cancellationToken);
    }

    private static string ReadText(object? result)
    {
        if (result is CallToolResult callResult)
            return Assert.IsType<TextContentBlock>(Assert.Single(callResult.Content)).Text;
        if (result is TextContent textContent) return textContent.Text;

        var contents = Assert.IsType<AIContent[]>(result);
        return Assert.IsType<TextContent>(Assert.Single(contents)).Text;
    }

    private static bool IsProcessRunning(string processId)
    {
        var pid = int.Parse(processId, System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void AssertProcessRunning(string processId)
    {
        var pid = int.Parse(processId, System.Globalization.CultureInfo.InvariantCulture);
        using var process = Process.GetProcessById(pid);
        Assert.False(process.HasExited, $"Owned fixture process {pid} exited before the forced abort boundary.");
    }

    private static void AssertProcessNotRunning(string processId)
    {
        var pid = int.Parse(processId, System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            using var process = Process.GetProcessById(pid);
            Assert.True(process.HasExited, $"Owned fixture process {pid} was still running when connection cleanup returned.");
        }
        catch (ArgumentException)
        {
            // The operating system has already released the process id.
        }
    }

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

    private static async Task CleanupProcessTreeAsync(string? processId)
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
            // Best-effort backstop after the assertion path; never leave a fixture running.
        }
    }

    private sealed class FailingOwnedProcess : IOwnedProcess
    {
        private readonly string _failureMode;
        private readonly ManualResetEventSlim? _finalWaitGate;

        public FailingOwnedProcess(string failureMode, ManualResetEventSlim? finalWaitGate = null)
        {
            _failureMode = failureMode;
            _finalWaitGate = finalWaitGate;
        }

        public TaskCompletionSource FinalWaitStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Id => 1234;

        public Stream StandardInput { get; } = new MemoryStream();

        public Stream StandardOutput { get; } = new MemoryStream();

        public Stream StandardError { get; } = new MemoryStream();

        public bool HasExited => false;

        public int KillCallCount { get; private set; }

        public int WaitCallCount { get; private set; }

        public int DisposeCallCount { get; private set; }

        public bool WaitForExit(TimeSpan timeout)
        {
            WaitCallCount++;
            if (_finalWaitGate is not null && timeout == Timeout.InfiniteTimeSpan)
            {
                FinalWaitStarted.TrySetResult();
                if (!_finalWaitGate.Wait(TimeSpan.FromSeconds(20)))
                    throw new TimeoutException("The final process-wait gate was not released.");
            }
            if (_failureMode == "wait-exception") throw new IOException("Injected WaitForExit failure.");
            return _failureMode != "wait-false";
        }

        public void KillTree()
        {
            KillCallCount++;
            if (_failureMode == "kill") throw new IOException("Injected KillTree failure.");
        }

        public void Dispose() => DisposeCallCount++;
    }

    private sealed class RealGatedStdioFactory : IMcpClientSessionFactory, IMcpProcessExitCleanup
    {
        private readonly SdkMcpClientSessionFactory _inner;
        private readonly ManualResetEventSlim? _allowAbort;
        private readonly Action? _disposeStarted;

        public RealGatedStdioFactory(
            ManualResetEventSlim releasePublication,
            TaskCompletionSource<int> processStarted,
            TaskCompletionSource connectFinished,
            ManualResetEventSlim? allowAbort = null,
            Action? disposeStarted = null,
            Action<DirectStdioClientTransport>? transportTracked = null)
        {
            _allowAbort = allowAbort;
            _disposeStarted = disposeStarted;
            _inner = new SdkMcpClientSessionFactory(
                (transport, cancellationToken) => SignallingNonCooperativeClientAsync(
                    transport,
                    cancellationToken,
                    connectFinished),
                options => new DirectStdioClientTransport(
                    options,
                    process =>
                    {
                        processStarted.TrySetResult(process.Id);
                        if (!releasePublication.Wait(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken))
                            throw new TimeoutException("The start/publication gate was not released.");
                    }),
                transportTracked);
        }

        public TaskCompletionSource AbortStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IMcpClientSession> ConnectAsync(McpServerDefinition server, CancellationToken cancellationToken)
        {
            using var registration = _disposeStarted is null ? default : cancellationToken.Register(_disposeStarted);
            return await _inner.ConnectAsync(server, cancellationToken);
        }

        void IMcpProcessExitCleanup.AbortOwnedProcesses()
        {
            AbortStarted.TrySetResult();
            if (_allowAbort is not null && !_allowAbort.Wait(TimeSpan.FromSeconds(20)))
                throw new TimeoutException("The factory abort gate was not released.");
            ((IMcpProcessExitCleanup)_inner).AbortOwnedProcesses();
        }

        void IMcpProcessExitCleanup.AbortOwnedProcesses(TimeSpan timeout)
        {
            AbortStarted.TrySetResult();
            if (_allowAbort is not null && !_allowAbort.Wait(TimeSpan.FromSeconds(20)))
                throw new TimeoutException("The factory abort gate was not released.");
            ((IMcpProcessExitCleanup)_inner).AbortOwnedProcesses(timeout);
        }
    }

    private sealed class LifecycleHarness : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "cf-mcp-lifecycle-" + Guid.NewGuid().ToString("N"));

        public LifecycleHarness(IMcpClientSessionFactory? factory = null)
        {
            Directory.CreateDirectory(_root);
            Files = new WorkspaceFiles(_root);
            Store = new McpConfigurationStore(new AppSettings());
            Factory = new TrackingSessionFactory();
            Manager = new McpConnectionManager(Store, factory ?? Factory);
            Gateway = new McpToolGateway(Store, Manager);
        }

        public WorkspaceFiles Files { get; }
        public McpConfigurationStore Store { get; }
        public TrackingSessionFactory Factory { get; }
        public McpConnectionManager Manager { get; }
        public McpToolGateway Gateway { get; }

        public void AddServer(
            string id,
            string transport,
            params string[] originalNames) =>
            AddServer(id, transport, 15, originalNames);

        public void AddServer(
            string id,
            string transport,
            int connectTimeoutSeconds,
            params string[] originalNames)
        {
            var definition = new McpServerDefinition
            {
                Id = id,
                Name = id,
                Enabled = true,
                Transport = transport == "stdio" ? McpTransportType.Stdio : McpTransportType.StreamableHttp,
                Command = transport == "stdio" ? "initial-command" : null,
                Url = transport == "http" ? "https://example.com/mcp" : null,
                ConnectTimeoutSeconds = connectTimeoutSeconds,
            };
            AddServer(definition, originalNames);
        }

        public void AddServer(McpServerDefinition definition, params string[] originalNames)
        {
            definition.EnabledTools = originalNames.Select(name => McpToolNaming.Create(definition.Id, name)).ToList();
            Store.Save(definition);
            Factory.SetTools(definition.Id, originalNames);
        }

        public Task<McpToolSnapshot> CreateSnapshotAsync(CancellationToken cancellationToken) =>
            Gateway.CreateInteractiveSnapshotAsync(Files, "session-1", cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await Manager.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class BlockingChatClient : IChatClient
    {
        public TaskCompletionSource FirstCallStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource FirstCallRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            FirstCallStarted.TrySetResult();
            await FirstCallRelease.Task;
            yield break;
        }

        public void ReleaseFirstCall() => FirstCallRelease.TrySetResult();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() => ReleaseFirstCall();
    }

    private sealed class DelayedSessionFactory : IMcpClientSessionFactory
    {
        private readonly TaskCompletionSource<IMcpClientSession> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ConnectStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IMcpClientSession> ConnectAsync(
            McpServerDefinition server,
            CancellationToken cancellationToken)
        {
            ConnectStarted.TrySetResult();
            return _completion.Task;
        }

        public void Complete(IMcpClientSession session) => _completion.TrySetResult(session);
    }

    private sealed class DisposableSession : IMcpClientSession
    {
        private int _disposeCount;

        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int DisposeCount => _disposeCount;

        public Task<IReadOnlyList<McpClientTool>> ListToolsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<McpClientTool>>([]);

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TrackingSessionFactory : IMcpClientSessionFactory
    {
        private readonly ConcurrentDictionary<string, string[]> _tools = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ConcurrentQueue<Exception>> _failures = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Func<TrackingSession, CancellationToken, Task<IReadOnlyList<McpClientTool>>>> _listBehaviors = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Func<TrackingSession, ValueTask>> _disposeBehaviors = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, List<TrackingSession>> _sessions = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _connectCounts = new(StringComparer.Ordinal);

        public int ConnectCount(string serverId) => _connectCounts.GetValueOrDefault(serverId);

        public TrackingSession[] Sessions(string serverId) =>
            _sessions.TryGetValue(serverId, out var sessions) ? sessions.ToArray() : [];

        public void SetTools(string serverId, string[] originalNames) => _tools[serverId] = originalNames;

        public void FailNextList(string serverId, Exception error) =>
            _failures.GetOrAdd(serverId, static _ => new ConcurrentQueue<Exception>()).Enqueue(error);

        public void SetListBehavior(
            string serverId,
            Func<TrackingSession, CancellationToken, Task<IReadOnlyList<McpClientTool>>> behavior) =>
            _listBehaviors[serverId] = behavior;

        public void ClearListBehavior(string serverId) => _listBehaviors.TryRemove(serverId, out _);

        public void SetDisposeBehavior(string serverId, Func<TrackingSession, ValueTask> behavior) =>
            _disposeBehaviors[serverId] = behavior;

        public Task<IMcpClientSession> ConnectAsync(
            McpServerDefinition server,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var connection = _connectCounts.AddOrUpdate(server.Id, 1, static (_, count) => count + 1);
            var client = new FakeMcpClient
            {
                Handler = (_, _) => Task.FromResult(McpPolicyToolTests.TextResult($"{server.Id}:{connection}")),
            };
            var tools = _tools.GetValueOrDefault(server.Id, [])
                .Select(name => McpPolicyToolTests.CreateTool(client, name))
                .ToArray();
            var session = new TrackingSession(this, server.Id, client, tools);
            _sessions.GetOrAdd(server.Id, static _ => []).Add(session);
            return Task.FromResult<IMcpClientSession>(session);
        }

        private async Task<IReadOnlyList<McpClientTool>> ListToolsAsync(
            TrackingSession session,
            CancellationToken cancellationToken)
        {
            if (_failures.TryGetValue(session.ServerId, out var failures) && failures.TryDequeue(out var error))
                throw error;
            if (_listBehaviors.TryGetValue(session.ServerId, out var behavior))
                return await behavior(session, cancellationToken);
            return session.Tools;
        }

        private ValueTask DisposeAsync(TrackingSession session) =>
            _disposeBehaviors.TryGetValue(session.ServerId, out var behavior)
                ? behavior(session)
                : ValueTask.CompletedTask;

        public sealed class TrackingSession(
            TrackingSessionFactory factory,
            string serverId,
            FakeMcpClient client,
            IReadOnlyList<McpClientTool> tools) : IMcpClientSession
        {
            private int _disposeCount;

            public string ServerId { get; } = serverId;
            public FakeMcpClient Client { get; } = client;
            public IReadOnlyList<McpClientTool> Tools { get; } = tools;
            public int DisposeCount => _disposeCount;

            public Task<IReadOnlyList<McpClientTool>> ListToolsAsync(CancellationToken cancellationToken) =>
                factory.ListToolsAsync(this, cancellationToken);

            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref _disposeCount);
                return factory.DisposeAsync(this);
            }
        }
    }
}
