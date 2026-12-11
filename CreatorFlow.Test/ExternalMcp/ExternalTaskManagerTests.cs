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
        await harness.Store("alpha").SaveAsync(foreign, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => manager.CancelAsync(
            "alpha", foreign.Id, TestContext.Current.CancellationToken));

        var persisted = await harness.Store("alpha").LoadAsync(foreign.Id, TestContext.Current.CancellationToken);
        Assert.Equal(ExternalTaskStatus.Running, persisted.Status);
        Assert.Null(persisted.CompletedUtc);
        Assert.False(persisted.CancellationRequested);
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
        public ExternalTaskManager? Manager { get; private set; }

        public string ProjectDirectory(string projectName) => Path.Combine(Projects.RootDirectory, projectName);

        public Task CreateProjectAsync(string projectName) =>
            Projects.CreateProjectAsync(projectName);

        public ExternalTaskStore Store(string projectName) => new(Projects.OpenProject(projectName));

        public ExternalTaskManager CreateManager(ExternalTaskRunner runner, Func<DateTime>? utcNow = null)
        {
            Manager = new ExternalTaskManager(Projects, Automation, runner, utcNow ?? (() => DateTime.UtcNow));
            return Manager;
        }

        public async ValueTask DisposeAsync()
        {
            if (Manager is not null) await Manager.DisposeAsync();
            await Automation.DisposeAsync();
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }
}
