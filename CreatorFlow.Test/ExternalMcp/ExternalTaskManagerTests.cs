using System.Collections.Concurrent;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test.ExternalMcp;

public class ExternalTaskManagerTests
{
    private static readonly DateTime Now = new(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Store_PersistsTaskContractAndCapsOutputAndError()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        var store = harness.Store("alpha");
        var task = new ExternalTask
        {
            ProjectName = "alpha",
            Type = ExternalTaskType.TimelineExport,
            Status = ExternalTaskStatus.Queued,
            CreatedUtc = Now,
            StartedUtc = Now.AddSeconds(1),
            Progress = 0.42,
            Output = new string('o', 20_050),
            Error = new string('e', 20_050),
            SessionId = "session-a",
            DelegationId = "delegation-a",
            MediaTaskId = "media-a",
            ExportPath = "exports/result.mp4",
            ClientIdHash = new string('a', 64),
            ClientIp = "127.0.0.1",
            CancellationRequested = true,
            FailureReason = "redacted_reason",
        };

        await store.SaveAsync(task, TestContext.Current.CancellationToken);
        var loaded = await store.LoadAsync(task.Id, TestContext.Current.CancellationToken);

        Assert.Equal(task.Id, loaded.Id);
        Assert.Equal("alpha", loaded.ProjectName);
        Assert.Equal(ExternalTaskType.TimelineExport, loaded.Type);
        Assert.Equal(ExternalTaskStatus.Queued, loaded.Status);
        Assert.Equal(Now, loaded.CreatedUtc);
        Assert.Equal(Now.AddSeconds(1), loaded.StartedUtc);
        Assert.Equal(0.42, loaded.Progress);
        Assert.Equal(20_000, loaded.Output.Length);
        Assert.Equal(20_000, loaded.Error!.Length);
        Assert.Equal("session-a", loaded.SessionId);
        Assert.Equal("delegation-a", loaded.DelegationId);
        Assert.Equal("media-a", loaded.MediaTaskId);
        Assert.Equal("exports/result.mp4", loaded.ExportPath);
        Assert.Equal(new string('a', 64), loaded.ClientIdHash);
        Assert.Equal("127.0.0.1", loaded.ClientIp);
        Assert.True(loaded.CancellationRequested);
        Assert.Equal("redacted_reason", loaded.FailureReason);
        var path = Path.Combine(harness.ProjectDirectory("alpha"), "externalTasks", task.Id + ".json");
        Assert.True(File.Exists(path));
        var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        Assert.Contains("\"type\": \"timelineExport\"", json, StringComparison.Ordinal);
        Assert.Contains("\"status\": \"queued\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartAsync_SameProjectActive_ThrowsConflictTaskActive()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = harness.CreateManager(async (_, _, _, ct) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new ExternalTaskResult();
        });
        var first = await manager.StartAsync(
            ExternalTaskType.Agent, "alpha", null, TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<ExternalTaskActiveException>(() => manager.StartAsync(
            ExternalTaskType.Delegation, "alpha", null, TestContext.Current.CancellationToken));

        Assert.Equal(409, error.StatusCode);
        Assert.Equal("task_active", error.Reason);
        release.TrySetResult();
        await WaitForTerminalAsync(harness, "alpha", first.Id);
    }

    [Fact]
    public async Task StartAsync_SynchronouslyBlockingRunner_ReturnsTaskAndAllowsCancellation()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        using var releaseRunner = new ManualResetEventSlim(false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var records = new ConcurrentDictionary<string, ExternalTask>();
        var manager = harness.CreateManager((_, _, _, ct) =>
        {
            using var registration = ct.Register(() => releaseRunner.Set());
            started.TrySetResult();
            releaseRunner.Wait();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new ExternalTaskResult());
        }, () => Now, _ => new SynchronousTaskStore(records));
        var startCall = Task.Run(() => manager.StartAsync(
            ExternalTaskType.Agent, "alpha", null, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var task = await startCall.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

            var canceled = await manager.CancelAsync("alpha", task.Id, TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.Equal(ExternalTaskStatus.Canceled, canceled.Status);
            Assert.Equal(Now, canceled.CompletedUtc);
        }
        finally
        {
            releaseRunner.Set();
            await startCall;
        }
    }

    [Fact]
    public async Task StartAsync_DifferentProjects_RunMediaTasksConcurrentlyWithoutHoldingLease()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        await harness.CreateProjectAsync("beta");
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = 0;
        var manager = harness.CreateManager(async (task, payload, context, ct) =>
        {
            Assert.Equal(task.ProjectName, payload);
            if (Interlocked.Increment(ref running) == 2) bothStarted.TrySetResult();
            await release.Task.WaitAsync(ct);
            using (await context.AcquireMutationLeaseAsync(ct))
            {
                await context.ReportProgressAsync(0.5, "halfway", ct);
            }

            return new ExternalTaskResult
            {
                Output = task.ProjectName,
                MediaTaskId = "media-" + task.ProjectName,
            };
        });

        var alpha = await manager.StartAsync(
            ExternalTaskType.Media,
            "alpha",
            new ExternalTaskPayload("alpha", new string('a', 64), "127.0.0.1"),
            TestContext.Current.CancellationToken);
        var beta = await manager.StartAsync(
            ExternalTaskType.Media,
            "beta",
            new ExternalTaskPayload("beta", new string('b', 64), "127.0.0.2"),
            TestContext.Current.CancellationToken);
        await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(ExternalTaskStatus.Running, (await manager.GetAsync(
            "alpha", alpha.Id, TestContext.Current.CancellationToken)).Status);
        Assert.Equal(ExternalTaskStatus.Running, (await manager.GetAsync(
            "beta", beta.Id, TestContext.Current.CancellationToken)).Status);
        Assert.Equal(new string('a', 64), alpha.ClientIdHash);
        Assert.Equal("127.0.0.1", alpha.ClientIp);
        using (await harness.Automation.AcquireAgentRunLockAsync(TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken))
        {
            // Long media work must not retain the shared mutation/model lease.
        }

        release.TrySetResult();
        var alphaDone = await WaitForTerminalAsync(harness, "alpha", alpha.Id);
        var betaDone = await WaitForTerminalAsync(harness, "beta", beta.Id);
        Assert.Equal(ExternalTaskStatus.Done, alphaDone.Status);
        Assert.Equal(ExternalTaskStatus.Done, betaDone.Status);
        Assert.Equal("media-alpha", alphaDone.MediaTaskId);
        Assert.Equal("media-beta", betaDone.MediaTaskId);
        Assert.Equal(1, alphaDone.Progress);
    }

    [Fact]
    public async Task StartAsync_SharedLeaseBusy_RemainsQueuedAndReadableUntilLeaseReleased()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRunner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = harness.CreateManager(async (_, _, _, ct) =>
        {
            started.TrySetResult();
            await releaseRunner.Task.WaitAsync(ct);
            return new ExternalTaskResult();
        });
        var lease = await harness.Automation.AcquireAgentRunLockAsync(TestContext.Current.CancellationToken);
        try
        {
            var task = await manager.StartAsync(
                ExternalTaskType.Agent, "alpha", null, TestContext.Current.CancellationToken);

            Assert.Equal(ExternalTaskStatus.Queued, task.Status);
            var read = await manager.GetAsync("alpha", task.Id, TestContext.Current.CancellationToken);
            Assert.Equal(ExternalTaskStatus.Queued, read.Status);
            Assert.Null(read.StartedUtc);
            Assert.False(started.Task.IsCompleted);
            var conflict = await Assert.ThrowsAsync<ExternalTaskActiveException>(() => manager.StartAsync(
                ExternalTaskType.Media, "alpha", null, TestContext.Current.CancellationToken));
            Assert.Equal("task_active", conflict.Reason);

            lease.Dispose();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            releaseRunner.TrySetResult();
            var done = await WaitForTerminalAsync(harness, "alpha", task.Id);
            Assert.Equal(ExternalTaskStatus.Done, done.Status);
            Assert.NotNull(done.StartedUtc);
        }
        finally
        {
            lease.Dispose();
            releaseRunner.TrySetResult();
        }
    }

    [Theory]
    [InlineData(ExternalTaskType.Agent)]
    [InlineData(ExternalTaskType.Delegation)]
    public async Task AgentAndDelegation_HoldSharedLeaseForWholeRun(ExternalTaskType type)
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = harness.CreateManager(async (_, _, _, ct) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new ExternalTaskResult();
        });
        var task = await manager.StartAsync(type, "alpha", null, TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using var lease = await harness.Automation.AcquireAgentRunLockAsync(timeout.Token);
        });

        release.TrySetResult();
        Assert.Equal(ExternalTaskStatus.Done, (await WaitForTerminalAsync(harness, "alpha", task.Id)).Status);
        using var acquired = await harness.Automation.AcquireAgentRunLockAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task CancelAsync_RunningTask_AwaitsOwnedCleanupPersistsCompletionAndReleasesLease()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = harness.CreateManager(async (_, _, _, ct) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new ExternalTaskResult();
            }
            finally
            {
                await Task.Delay(50, CancellationToken.None);
                cleanedUp.TrySetResult();
            }
        }, () => Now);
        var task = await manager.StartAsync(
            ExternalTaskType.Agent, "alpha", null, TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var canceled = await manager.CancelAsync("alpha", task.Id, TestContext.Current.CancellationToken);

        Assert.True(cleanedUp.Task.IsCompleted);
        Assert.Equal(ExternalTaskStatus.Canceled, canceled.Status);
        Assert.Equal(Now, canceled.CompletedUtc);
        Assert.Equal("canceled", canceled.FailureReason);
        Assert.True(canceled.CancellationRequested);
        var persisted = await manager.GetAsync("alpha", task.Id, TestContext.Current.CancellationToken);
        Assert.Equal(ExternalTaskStatus.Canceled, persisted.Status);
        Assert.Equal(Now, persisted.CompletedUtc);
        using var lease = await harness.Automation.AcquireAgentRunLockAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task CancelAsync_RunnerCleanupThrowsAfterCancellation_StillPersistsCanceledWithoutRawError()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = harness.CreateManager(async (_, _, _, ct) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new ExternalTaskResult();
            }
            finally
            {
                cleanedUp.TrySetResult();
                throw new IOException("raw-cleanup-secret");
            }
        }, () => Now);
        var task = await manager.StartAsync(
            ExternalTaskType.Agent, "alpha", null, TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var canceled = await manager.CancelAsync("alpha", task.Id, TestContext.Current.CancellationToken);

        Assert.True(cleanedUp.Task.IsCompleted);
        Assert.Equal(ExternalTaskStatus.Canceled, canceled.Status);
        Assert.Equal("canceled", canceled.FailureReason);
        Assert.Equal(Now, canceled.CompletedUtc);
        Assert.Null(canceled.Error);
        Assert.DoesNotContain("raw-cleanup-secret", canceled.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancelAsync_ThrowingTokenCallback_StillAwaitsCleanupAndReturnsPersistedCanceled()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = harness.CreateManager(async (_, _, _, ct) =>
        {
            using var registration = ct.Register(() =>
                throw new InvalidOperationException("raw-callback-secret"));
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new ExternalTaskResult();
            }
            finally
            {
                cleanupStarted.TrySetResult();
                await allowCleanup.Task;
                cleanedUp.TrySetResult();
            }
        }, () => Now);
        var task = await manager.StartAsync(
            ExternalTaskType.Agent, "alpha", null, TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var cancelCall = manager.CancelAsync("alpha", task.Id, TestContext.Current.CancellationToken);
        try
        {
            await cleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.False(cancelCall.IsCompleted,
                "Cancellation returned before the gated owned cleanup completed.");
            allowCleanup.TrySetResult();
            var canceled = await cancelCall.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.True(cleanedUp.Task.IsCompleted);
            Assert.Equal(ExternalTaskStatus.Canceled, canceled.Status);
            Assert.Equal(Now, canceled.CompletedUtc);
            Assert.Equal("canceled", canceled.FailureReason);
            Assert.True(canceled.CancellationRequested);
            Assert.Null(canceled.Error);
            var persisted = await manager.GetAsync("alpha", task.Id, TestContext.Current.CancellationToken);
            Assert.Equal(ExternalTaskStatus.Canceled, persisted.Status);
            Assert.Equal(Now, persisted.CompletedUtc);
        }
        finally
        {
            allowCleanup.TrySetResult();
        }
    }

    [Fact]
    public async Task CancelAsync_QueuedTask_NeverStartsRunnerAndPersistsCanceled()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        var runnerCalls = 0;
        var manager = harness.CreateManager((_, _, _, _) =>
        {
            Interlocked.Increment(ref runnerCalls);
            return Task.FromResult(new ExternalTaskResult());
        }, () => Now);
        using var lease = await harness.Automation.AcquireAgentRunLockAsync(TestContext.Current.CancellationToken);
        var task = await manager.StartAsync(
            ExternalTaskType.Agent, "alpha", null, TestContext.Current.CancellationToken);

        var canceled = await manager.CancelAsync("alpha", task.Id, TestContext.Current.CancellationToken);

        Assert.Equal(ExternalTaskStatus.Canceled, canceled.Status);
        Assert.Equal(Now, canceled.CompletedUtc);
        Assert.Null(canceled.StartedUtc);
        Assert.Equal("canceled", canceled.FailureReason);
        Assert.True(canceled.CancellationRequested);
        Assert.Equal(0, Volatile.Read(ref runnerCalls));
    }

    [Fact]
    public async Task CancelAsync_UnregisteredTask_DoesNotMutatePersistedRecord()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        var manager = harness.CreateManager((_, _, _, _) => Task.FromResult(new ExternalTaskResult()));
        var foreign = new ExternalTask
        {
            ProjectName = "alpha",
            Type = ExternalTaskType.Agent,
            Status = ExternalTaskStatus.Running,
            CreatedUtc = Now,
            StartedUtc = Now,
        };
        // Drain startup reconciliation before seeding the foreign record this test intends to preserve.
        await Assert.ThrowsAnyAsync<IOException>(() => manager.GetAsync(
            "alpha", foreign.Id, TestContext.Current.CancellationToken));
        await harness.Store("alpha").SaveAsync(foreign, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => manager.CancelAsync(
            "alpha", foreign.Id, TestContext.Current.CancellationToken));

        var persisted = await harness.Store("alpha").LoadAsync(foreign.Id, TestContext.Current.CancellationToken);
        Assert.Equal(ExternalTaskStatus.Running, persisted.Status);
        Assert.Null(persisted.CompletedUtc);
        Assert.False(persisted.CancellationRequested);
    }

    [Fact]
    public async Task ReplacementManager_CancelsAndAwaitsLiveOwnerBeforeSameProjectStart()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldCancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var concurrencySync = new object();
        var activeRunners = 0;
        var maximumActiveRunners = 0;

        void EnterRunner()
        {
            lock (concurrencySync)
            {
                activeRunners++;
                maximumActiveRunners = Math.Max(maximumActiveRunners, activeRunners);
            }
        }

        void ExitRunner()
        {
            lock (concurrencySync) activeRunners--;
        }

        var oldManager = harness.CreateManager(async (_, _, _, ct) =>
        {
            EnterRunner();
            using var registration = ct.Register(() => oldCancellationObserved.TrySetResult());
            try
            {
                oldStarted.TrySetResult();
                await Task.WhenAny(releaseOld.Task, Task.Delay(Timeout.InfiniteTimeSpan, ct));
                await releaseOld.Task;
                return new ExternalTaskResult { Output = "old-runner-must-not-win" };
            }
            finally
            {
                ExitRunner();
            }
        }, () => Now);
        var oldTask = await oldManager.StartAsync(
            ExternalTaskType.Media, "alpha", null, TestContext.Current.CancellationToken);
        await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var replacement = harness.CreateManager((_, _, _, _) =>
        {
            EnterRunner();
            try
            {
                newStarted.TrySetResult();
                return Task.FromResult(new ExternalTaskResult { Output = "replacement" });
            }
            finally
            {
                ExitRunner();
            }
        }, () => Now.AddMinutes(1));
        try
        {
            var replacementStart = replacement.StartAsync(
                ExternalTaskType.Media, "alpha", null, TestContext.Current.CancellationToken);
            await Task.WhenAny(replacementStart, oldCancellationObserved.Task)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.False(replacementStart.IsCompleted,
                "Replacement admitted same-project work before the live old owner finished cleanup.");
            Assert.True(oldCancellationObserved.Task.IsCompleted);
            Assert.False(newStarted.Task.IsCompleted);

            releaseOld.TrySetResult();
            var replacementTask = await replacementStart.WaitAsync(
                TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await WaitForTerminalAsync(harness, "alpha", replacementTask.Id);
        }
        finally
        {
            releaseOld.TrySetResult();
        }

        var oldPersisted = await harness.Store("alpha").LoadAsync(
            oldTask.Id, TestContext.Current.CancellationToken);
        Assert.Equal(ExternalTaskStatus.Canceled, oldPersisted.Status);
        Assert.Equal("manager_disposed", oldPersisted.FailureReason);
        Assert.NotEqual("old-runner-must-not-win", oldPersisted.Output);
        Assert.Equal(1, maximumActiveRunners);
        Assert.Equal(0, activeRunners);
    }

    [Fact]
    public async Task ReplacementChain_PreservesCleanupFailureAndAwaitsOldestExecution()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldCleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowOldCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldCleanedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var managerA = harness.CreateManager(async (_, _, _, ct) =>
        {
            using var registration = ct.Register(() =>
                throw new InvalidOperationException("raw-replacement-callback-secret"));
            oldStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new ExternalTaskResult();
            }
            finally
            {
                oldCleanupStarted.TrySetResult();
                await allowOldCleanup.Task;
                oldCleanedUp.TrySetResult();
            }
        }, () => Now);
        harness.ExpectCleanupFailure(managerA);
        var oldTask = await managerA.StartAsync(
            ExternalTaskType.Media, "alpha", null, TestContext.Current.CancellationToken);
        await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var runnerBCalls = 0;
        var runnerCCalls = 0;
        var managerB = harness.CreateManager((_, _, _, _) =>
        {
            Interlocked.Increment(ref runnerBCalls);
            return Task.FromResult(new ExternalTaskResult());
        }, () => Now.AddMinutes(1));
        harness.ExpectCleanupFailure(managerB);
        var startB = managerB.StartAsync(
            ExternalTaskType.Media, "alpha", null, TestContext.Current.CancellationToken);
        await oldCleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var managerC = harness.CreateManager((_, _, _, _) =>
        {
            Interlocked.Increment(ref runnerCCalls);
            return Task.FromResult(new ExternalTaskResult());
        }, () => Now.AddMinutes(2));
        harness.ExpectCleanupFailure(managerC);
        var startC = managerC.StartAsync(
            ExternalTaskType.Media, "alpha", null, TestContext.Current.CancellationToken);

        try
        {
            await Task.Delay(200, TestContext.Current.CancellationToken);
            var beforeCleanup = await harness.Store("alpha").LoadAsync(
                oldTask.Id, TestContext.Current.CancellationToken);

            Assert.False(startC.IsCompleted,
                "C reconciled/admitted before A's gated cleanup completed.");
            Assert.Equal(ExternalTaskStatus.Running, beforeCleanup.Status);
            Assert.Equal(0, Volatile.Read(ref runnerBCalls));
            Assert.Equal(0, Volatile.Read(ref runnerCCalls));

            allowOldCleanup.TrySetResult();
            var errorB = await Assert.ThrowsAsync<ExternalTaskCleanupException>(() => startB);
            var errorC = await Assert.ThrowsAsync<ExternalTaskCleanupException>(() => startC);

            Assert.True(oldCleanedUp.Task.IsCompleted);
            Assert.DoesNotContain("raw-replacement-callback-secret", errorB.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("raw-replacement-callback-secret", errorC.Message, StringComparison.Ordinal);
            var persisted = await harness.Store("alpha").LoadAsync(
                oldTask.Id, TestContext.Current.CancellationToken);
            Assert.Equal(ExternalTaskStatus.Canceled, persisted.Status);
            Assert.Equal(Now, persisted.CompletedUtc);
            Assert.Equal("manager_disposed", persisted.FailureReason);
            Assert.Single(await harness.Store("alpha").ListAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            allowOldCleanup.TrySetResult();
            await WaitForFailureReasonAsync(harness, "alpha", oldTask.Id, "manager_disposed");
        }
    }

    [Fact]
    public async Task Restart_ReconcilesOnlyNonterminalTasksWithoutResumeOrRequeue()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        var store = harness.Store("alpha");
        var queued = SeedTask("alpha", ExternalTaskStatus.Queued, Now.AddMinutes(-3));
        var running = SeedTask("alpha", ExternalTaskStatus.Running, Now.AddMinutes(-2));
        running.StartedUtc = Now.AddMinutes(-2);
        var done = SeedTask("alpha", ExternalTaskStatus.Done, Now.AddMinutes(-1));
        done.StartedUtc = Now.AddMinutes(-1);
        done.CompletedUtc = Now;
        done.Progress = 1;
        done.Output = "keep";
        done.FailureReason = "keep-terminal-metadata";
        await store.SaveAsync(queued, TestContext.Current.CancellationToken);
        await store.SaveAsync(running, TestContext.Current.CancellationToken);
        await store.SaveAsync(done, TestContext.Current.CancellationToken);
        var runnerCalls = 0;
        var manager = harness.CreateManager((_, _, _, _) =>
        {
            Interlocked.Increment(ref runnerCalls);
            return Task.FromResult(new ExternalTaskResult());
        }, () => Now.AddMinutes(1));

        var reconciledQueued = await manager.GetAsync("alpha", queued.Id, TestContext.Current.CancellationToken);
        var reconciledRunning = await manager.GetAsync("alpha", running.Id, TestContext.Current.CancellationToken);
        var terminal = await manager.GetAsync("alpha", done.Id, TestContext.Current.CancellationToken);

        foreach (var task in new[] { reconciledQueued, reconciledRunning })
        {
            Assert.Equal(ExternalTaskStatus.Canceled, task.Status);
            Assert.Equal(Now.AddMinutes(1), task.CompletedUtc);
            Assert.Equal("host_restart", task.FailureReason);
            Assert.True(task.CancellationRequested);
        }

        Assert.Equal(ExternalTaskStatus.Done, terminal.Status);
        Assert.Equal(Now, terminal.CompletedUtc);
        Assert.Equal("keep-terminal-metadata", terminal.FailureReason);
        Assert.Equal("keep", terminal.Output);
        Assert.Equal(0, Volatile.Read(ref runnerCalls));
        Assert.Equal(3, (await store.ListAsync(TestContext.Current.CancellationToken)).Count);
    }

    [Fact]
    public async Task StartAsync_NewRunnerExecutesOnlyAfterStartupReconciliation()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        var stale = SeedTask("alpha", ExternalTaskStatus.Running, Now.AddMinutes(-1));
        stale.StartedUtc = Now.AddMinutes(-1);
        await harness.Store("alpha").SaveAsync(stale, TestContext.Current.CancellationToken);
        ExternalTaskStatus? observedStaleStatus = null;
        var manager = harness.CreateManager(async (_, _, _, _) =>
        {
            observedStaleStatus = (await harness.Store("alpha").LoadAsync(
                stale.Id, TestContext.Current.CancellationToken)).Status;
            return new ExternalTaskResult();
        }, () => Now);

        var started = await manager.StartAsync(
            ExternalTaskType.Media, "alpha", null, TestContext.Current.CancellationToken);
        var done = await WaitForTerminalAsync(harness, "alpha", started.Id);

        Assert.Equal(ExternalTaskStatus.Done, done.Status);
        Assert.Equal(ExternalTaskStatus.Canceled, observedStaleStatus);
        Assert.Equal("host_restart", (await harness.Store("alpha").LoadAsync(
            stale.Id, TestContext.Current.CancellationToken)).FailureReason);
    }

    [Fact]
    public async Task RunnerErrorAndResult_PersistTerminalStateCapTextAndCleanActiveRegistration()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        var calls = 0;
        var manager = harness.CreateManager((_, _, _, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                throw new InvalidOperationException("raw-secret-value" + new string('x', 20_050));
            return Task.FromResult(new ExternalTaskResult { Output = new string('o', 20_050) });
        }, () => Now);

        var failed = await manager.StartAsync(
            ExternalTaskType.Agent, "alpha", null, TestContext.Current.CancellationToken);
        var error = await WaitForTerminalAsync(harness, "alpha", failed.Id);

        Assert.Equal(ExternalTaskStatus.Error, error.Status);
        Assert.Equal(Now, error.CompletedUtc);
        Assert.Equal("runner_error", error.FailureReason);
        Assert.Equal("External task failed.", error.Error);
        Assert.DoesNotContain("raw-secret-value", error.Error, StringComparison.Ordinal);
        using (await harness.Automation.AcquireAgentRunLockAsync(TestContext.Current.CancellationToken))
        {
            // A failed runner must release the shared lease.
        }

        var succeeded = await manager.StartAsync(
            ExternalTaskType.Agent, "alpha", null, TestContext.Current.CancellationToken);
        var done = await WaitForTerminalAsync(harness, "alpha", succeeded.Id);
        Assert.Equal(ExternalTaskStatus.Done, done.Status);
        Assert.Equal(20_000, done.Output.Length);
        Assert.Equal(Now, done.CompletedUtc);
    }

    [Fact]
    public async Task StartAsync_SuccessfulRunner_DoesNotInvokeRegisteredCancellationFinalizer()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        var finalizerCalls = 0;
        var manager = harness.CreateManager((_, _, context, _) =>
        {
            context.RegisterCancellationFinalizer(_ =>
            {
                Interlocked.Increment(ref finalizerCalls);
                return Task.CompletedTask;
            });
            return Task.FromResult(new ExternalTaskResult { Output = "retained" });
        }, () => Now);

        var task = await manager.StartAsync(
            ExternalTaskType.Agent, "alpha", null, TestContext.Current.CancellationToken);
        var done = await WaitForTerminalAsync(harness, "alpha", task.Id);

        Assert.Equal(ExternalTaskStatus.Done, done.Status);
        Assert.Equal("retained", done.Output);
        Assert.Equal(0, finalizerCalls);
    }

    [Fact]
    public async Task CancelAsync_RegisteredFinalizerFailure_SanitizesFailsClosedAndRunsOnlyOnce()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        var finalizerRegistered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationPersisted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalizerCalls = 0;
        var manager = harness.CreateManager(async (_, _, context, _) =>
        {
            context.RegisterCancellationFinalizer(_ =>
            {
                Interlocked.Increment(ref finalizerCalls);
                throw new IOException("raw-finalizer-secret");
            });
            finalizerRegistered.TrySetResult();
            await cancellationPersisted.Task;
            return new ExternalTaskResult { Output = "must-not-survive" };
        }, () => Now, files => new NotifyingTaskStore(files, task =>
        {
            if (task.CancellationRequested) cancellationPersisted.TrySetResult();
            return Task.CompletedTask;
        }));
        harness.ExpectCleanupFailure(manager);
        var task = await manager.StartAsync(
            ExternalTaskType.Agent, "alpha", null, TestContext.Current.CancellationToken);
        await finalizerRegistered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var cancelPending = manager.CancelAsync("alpha", task.Id, TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<ExternalTaskCleanupException>(() => cancelPending.WaitAsync(
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.DoesNotContain("raw-finalizer-secret", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, finalizerCalls);
        var conflict = await Assert.ThrowsAsync<ExternalTaskActiveException>(() => manager.StartAsync(
            ExternalTaskType.Media, "alpha", null, TestContext.Current.CancellationToken));
        Assert.Equal("task_active", conflict.Reason);
        var persisted = await harness.Store("alpha").LoadAsync(task.Id, TestContext.Current.CancellationToken);
        Assert.Equal(ExternalTaskStatus.Running, persisted.Status);
        Assert.True(persisted.CancellationRequested);
        Assert.Null(persisted.CompletedUtc);
        Assert.NotEqual("must-not-survive", persisted.Output);

        await Assert.ThrowsAsync<ExternalTaskCleanupException>(() => manager.DisposeAsync().AsTask());
        Assert.Equal(1, finalizerCalls);
    }

    [Fact]
    public async Task TerminalCompletion_ReleasesPayloadAndCancelLoadsPersistedTerminalRecord()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        WeakReference? payloadReference = null;
        var manager = harness.CreateManager((_, payload, _, _) =>
        {
            payloadReference = new WeakReference(payload);
            return Task.FromResult(new ExternalTaskResult { Output = "persisted-terminal" });
        }, () => Now);
        var task = await StartWithTransientPayload(manager);
        var done = await WaitForTerminalAsync(harness, "alpha", task.Id);

        var canceled = await manager.CancelAsync("alpha", task.Id, TestContext.Current.CancellationToken);
        var repeated = await manager.CancelAsync("alpha", task.Id, TestContext.Current.CancellationToken);

        Assert.Equal(ExternalTaskStatus.Done, canceled.Status);
        Assert.Equal("persisted-terminal", canceled.Output);
        Assert.Equal(canceled.CompletedUtc, repeated.CompletedUtc);
        Assert.NotNull(payloadReference);
        for (var attempt = 0; attempt < 20 && payloadReference.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        Assert.False(payloadReference.IsAlive, "Terminal execution retained its opaque runner payload.");
        Assert.Equal(ExternalTaskStatus.Done, done.Status);
    }

    [Fact]
    public async Task DoneSaveFailure_DuringDispose_DoesNotInvokeRegisteredFinalizer()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        var failedSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalizerCalls = 0;
        ExternalTaskManager? manager = null;
        Task? disposePending = null;
        manager = harness.CreateManager((_, _, context, _) =>
        {
            context.RegisterCancellationFinalizer(_ =>
            {
                Interlocked.Increment(ref finalizerCalls);
                return Task.CompletedTask;
            });
            return Task.FromResult(new ExternalTaskResult { Output = "uncertain-done" });
        }, () => Now, files => new FaultInjectingTaskStore(
            files,
            task => task.Status == ExternalTaskStatus.Done,
            failedSave,
            beforeSave: task =>
            {
                if (task.Status == ExternalTaskStatus.Done)
                    disposePending = manager!.DisposeAsync().AsTask();
                return Task.CompletedTask;
            }));
        harness.ExpectPersistenceFailure(manager);
        var task = await manager.StartAsync(
            ExternalTaskType.Agent, "alpha", null, TestContext.Current.CancellationToken);

        await failedSave.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.NotNull(disposePending);
        var error = await Assert.ThrowsAsync<ExternalTaskPersistenceException>(() => disposePending.WaitAsync(
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.DoesNotContain("injected disk failure", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, finalizerCalls);
        var persisted = await harness.Store("alpha").LoadAsync(task.Id, TestContext.Current.CancellationToken);
        Assert.Equal(ExternalTaskStatus.Running, persisted.Status);
        Assert.Null(persisted.CompletedUtc);
        Assert.NotEqual("uncertain-done", persisted.Output);
    }

    [Theory]
    [InlineData("queuedCancel")]
    [InlineData("runningCancel")]
    [InlineData("done")]
    [InlineData("dispose")]
    public async Task TerminalSaveFailure_PropagatesAndFailsClosedWithoutCommittingMemory(string scenario)
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        var runnerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminalStatus = scenario == "done" ? ExternalTaskStatus.Done : ExternalTaskStatus.Canceled;
        var manager = harness.CreateManager(async (_, _, _, ct) =>
        {
            runnerStarted.TrySetResult();
            if (scenario != "done") await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new ExternalTaskResult { Output = "must-not-commit-on-save-failure" };
        }, () => Now, files => new FaultInjectingTaskStore(
            files, task => task.Status == terminalStatus, failedSave));
        harness.ExpectPersistenceFailure(manager);
        using var lease = scenario == "queuedCancel"
            ? await harness.Automation.AcquireAgentRunLockAsync(TestContext.Current.CancellationToken)
            : null;
        var task = await manager.StartAsync(
            ExternalTaskType.Agent, "alpha", null, TestContext.Current.CancellationToken);
        ExternalTaskPersistenceException persistenceError;

        if (scenario == "queuedCancel")
        {
            Assert.False(runnerStarted.Task.IsCompleted);
            persistenceError = await Assert.ThrowsAsync<ExternalTaskPersistenceException>(() => manager.CancelAsync(
                "alpha", task.Id, TestContext.Current.CancellationToken));
        }
        else
        {
            await runnerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            if (scenario == "runningCancel")
            {
                persistenceError = await Assert.ThrowsAsync<ExternalTaskPersistenceException>(() => manager.CancelAsync(
                    "alpha", task.Id, TestContext.Current.CancellationToken));
            }
            else if (scenario == "done")
            {
                await failedSave.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                var conflict = await Assert.ThrowsAsync<ExternalTaskActiveException>(() => manager.StartAsync(
                    ExternalTaskType.Media, "alpha", null, TestContext.Current.CancellationToken));
                Assert.Equal("task_active", conflict.Reason);
                persistenceError = await Assert.ThrowsAsync<ExternalTaskPersistenceException>(
                    () => manager.DisposeAsync().AsTask());
            }
            else
            {
                persistenceError = await Assert.ThrowsAsync<ExternalTaskPersistenceException>(
                    () => manager.DisposeAsync().AsTask());
            }
        }

        Assert.DoesNotContain("injected disk failure", persistenceError.Message, StringComparison.Ordinal);
        if (scenario is "queuedCancel" or "runningCancel")
        {
            var conflict = await Assert.ThrowsAsync<ExternalTaskActiveException>(() => manager.StartAsync(
                ExternalTaskType.Media, "alpha", null, TestContext.Current.CancellationToken));
            Assert.Equal("task_active", conflict.Reason);
            await Assert.ThrowsAsync<ExternalTaskPersistenceException>(() => manager.DisposeAsync().AsTask());
        }

        var persisted = await harness.Store("alpha").LoadAsync(task.Id, TestContext.Current.CancellationToken);
        Assert.Equal(scenario == "queuedCancel" ? ExternalTaskStatus.Queued : ExternalTaskStatus.Running,
            persisted.Status);
        Assert.Null(persisted.CompletedUtc);
        Assert.Null(persisted.FailureReason);
        Assert.Equal(scenario is "queuedCancel" or "runningCancel", persisted.CancellationRequested);
        Assert.NotEqual("must-not-commit-on-save-failure", persisted.Output);
    }

    [Fact]
    public async Task DisposeAsync_CancelsRunningAndQueuedTasksAndReleasesLease()
    {
        await using var harness = new TaskHarness();
        await harness.CreateProjectAsync("alpha");
        await harness.CreateProjectAsync("beta");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = harness.CreateManager(async (_, _, _, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new ExternalTaskResult();
        }, () => Now);
        var running = await manager.StartAsync(
            ExternalTaskType.Agent, "alpha", null, TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var queued = await manager.StartAsync(
            ExternalTaskType.Agent, "beta", null, TestContext.Current.CancellationToken);
        Assert.Equal(ExternalTaskStatus.Queued, (await manager.GetAsync(
            "beta", queued.Id, TestContext.Current.CancellationToken)).Status);

        await manager.DisposeAsync();

        foreach (var (project, id) in new[] { ("alpha", running.Id), ("beta", queued.Id) })
        {
            var task = await harness.Store(project).LoadAsync(id, TestContext.Current.CancellationToken);
            Assert.Equal(ExternalTaskStatus.Canceled, task.Status);
            Assert.Equal(Now, task.CompletedUtc);
            Assert.Equal("manager_disposed", task.FailureReason);
            Assert.True(task.CancellationRequested);
        }

        using var lease = await harness.Automation.AcquireAgentRunLockAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<ExternalTask> StartWithTransientPayload(ExternalTaskManager manager) =>
        await manager.StartAsync(
            ExternalTaskType.Agent,
            "alpha",
            new ExternalTaskPayload(new object()),
            TestContext.Current.CancellationToken);

    private static ExternalTask SeedTask(string projectName, ExternalTaskStatus status, DateTime createdUtc) => new()
    {
        ProjectName = projectName,
        Type = ExternalTaskType.Agent,
        Status = status,
        CreatedUtc = createdUtc,
    };

    private static async Task<ExternalTask> WaitForTerminalAsync(
        TaskHarness harness, string projectName, string taskId)
    {
        var ct = TestContext.Current.CancellationToken;
        var timeout = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < timeout)
        {
            var task = await harness.Store(projectName).LoadAsync(taskId, ct);
            if (task.Status is not (ExternalTaskStatus.Queued or ExternalTaskStatus.Running)) return task;
            await Task.Delay(20, ct);
        }

        var last = await harness.Store(projectName).LoadAsync(taskId, ct);
        Assert.Fail($"Task {taskId} did not finish; last state was {last.Status}; error={last.Error}");
        return last;
    }

    private static async Task WaitForFailureReasonAsync(
        TaskHarness harness, string projectName, string taskId, string expectedReason)
    {
        var ct = TestContext.Current.CancellationToken;
        var timeout = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < timeout)
        {
            var task = await harness.Store(projectName).LoadAsync(taskId, ct);
            if (task.FailureReason == expectedReason && task.CompletedUtc is not null) return;
            await Task.Delay(20, ct);
        }

        var last = await harness.Store(projectName).LoadAsync(taskId, ct);
        Assert.Fail($"Task {taskId} did not persist {expectedReason}; last state={last.Status}, reason={last.FailureReason}");
    }

    private sealed class SynchronousTaskStore(ConcurrentDictionary<string, ExternalTask> records) : IExternalTaskStore
    {
        public Task SaveAsync(ExternalTask task, CancellationToken ct = default)
        {
            records[task.Id] = task.Copy();
            return Task.CompletedTask;
        }

        public Task<ExternalTask> LoadAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(records[id].Copy());

        public Task<IReadOnlyList<ExternalTask>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ExternalTask>>(records.Values.Select(task => task.Copy()).ToList());
    }

    private sealed class NotifyingTaskStore(WorkspaceFiles files, Func<ExternalTask, Task> onTaskSaved) : IExternalTaskStore
    {
        private readonly ExternalTaskStore _inner = new(files);

        public async Task SaveAsync(ExternalTask task, CancellationToken ct = default)
        {
            await _inner.SaveAsync(task, ct);
            await onTaskSaved(task);
        }

        public Task<ExternalTask> LoadAsync(string id, CancellationToken ct = default) => _inner.LoadAsync(id, ct);

        public Task<IReadOnlyList<ExternalTask>> ListAsync(CancellationToken ct = default) => _inner.ListAsync(ct);
    }

    private sealed class FaultInjectingTaskStore : IExternalTaskStore
    {
        private readonly ExternalTaskStore _inner;
        private readonly Func<ExternalTask, bool> _shouldFail;
        private readonly TaskCompletionSource _failedSave;
        private readonly Func<ExternalTask, Task>? _beforeSave;

        public FaultInjectingTaskStore(
            WorkspaceFiles files,
            Func<ExternalTask, bool> shouldFail,
            TaskCompletionSource failedSave,
            Func<ExternalTask, Task>? beforeSave = null)
        {
            _inner = new ExternalTaskStore(files);
            _shouldFail = shouldFail;
            _failedSave = failedSave;
            _beforeSave = beforeSave;
        }

        public async Task SaveAsync(ExternalTask task, CancellationToken ct = default)
        {
            if (_beforeSave is not null) await _beforeSave(task);
            if (_shouldFail(task))
            {
                _failedSave.TrySetResult();
                throw new IOException("injected disk failure");
            }

            await _inner.SaveAsync(task, ct);
        }

        public Task<ExternalTask> LoadAsync(string id, CancellationToken ct = default) => _inner.LoadAsync(id, ct);

        public Task<IReadOnlyList<ExternalTask>> ListAsync(CancellationToken ct = default) => _inner.ListAsync(ct);
    }

    private sealed class TaskHarness : IAsyncDisposable
    {
        public TaskHarness()
        {
            Root = Path.Combine(Path.GetTempPath(), "cf-external-task-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Projects = new ProjectStore(Path.Combine(Root, "workspaces"));
            Automation = new AutomationManager(Projects, new ExternalMcpUnusedChatClient());
        }

        public string Root { get; }
        public ProjectStore Projects { get; }
        public AutomationManager Automation { get; }
        private List<ExternalTaskManager> Managers { get; } = [];
        private HashSet<ExternalTaskManager> ExpectedPersistenceFailures { get; } = [];
        private HashSet<ExternalTaskManager> ExpectedCleanupFailures { get; } = [];

        public string ProjectDirectory(string projectName) => Path.Combine(Projects.RootDirectory, projectName);

        public Task CreateProjectAsync(string projectName) =>
            Projects.CreateProjectAsync(projectName);

        public ExternalTaskStore Store(string projectName) => new(Projects.OpenProject(projectName));

        public ExternalTaskManager CreateManager(
            ExternalTaskRunner runner,
            Func<DateTime>? utcNow = null,
            Func<WorkspaceFiles, IExternalTaskStore>? storeFactory = null)
        {
            var manager = new ExternalTaskManager(
                Projects, Automation, runner, utcNow ?? (() => DateTime.UtcNow), storeFactory);
            Managers.Add(manager);
            return manager;
        }

        public void ExpectPersistenceFailure(ExternalTaskManager manager) =>
            ExpectedPersistenceFailures.Add(manager);

        public void ExpectCleanupFailure(ExternalTaskManager manager) =>
            ExpectedCleanupFailures.Add(manager);

        public async ValueTask DisposeAsync()
        {
            for (var index = Managers.Count - 1; index >= 0; index--)
            {
                try
                {
                    await Managers[index].DisposeAsync();
                }
                catch (ExternalTaskPersistenceException) when (ExpectedPersistenceFailures.Contains(Managers[index]))
                {
                    // Fault-injection tests assert the propagated failure before harness cleanup.
                }
                catch (Exception) when (ExpectedCleanupFailures.Contains(Managers[index]))
                {
                    // Replacement-chain tests assert sanitized failures before harness cleanup.
                }
            }

            await Automation.DisposeAsync();
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }
}
