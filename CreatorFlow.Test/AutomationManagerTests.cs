using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Workspace;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace CreatorFlow.Test;

public class AutomationManagerTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task OnceDue_StartIsIdempotent_RunsOnceThenDisables()
    {
        var (projects, root) = CreateWorkspace();
        var client = new FakeChatClient("done");
        var now = Now;
        var manager = new AutomationManager(projects, client, () => now);
        try
        {
            var (files, definition) = await SeedAsync(projects);
            manager.Start();
            manager.Start();

            now = definition.NextRunUtc!.Value.AddSeconds(-1);
            await manager.TickAsync(now);
            Assert.Empty(await new AutomationRunStore(files).ListAsync());

            now = definition.NextRunUtc.Value;
            await manager.TickAsync(now);
            var terminal = await WaitForTerminalAsync(files);
            AssertTerminal(terminal, AutomationRunStatus.Done);
            await manager.TickAsync(now.AddSeconds(1));

            var run = Assert.Single(await new AutomationRunStore(files).ListAsync());
            Assert.Equal(terminal.Id, run.Id);
            Assert.Equal(AutomationRunTrigger.Scheduled, run.Trigger);
            AssertTerminal(run, AutomationRunStatus.Done);
            Assert.Equal("done", run.Output);
            Assert.Equal(now, run.StartedUtc);
            Assert.NotNull(run.CompletedUtc);
            Assert.NotEqual(run.OwnerSessionId, run.SessionId);

            var persisted = await new AutomationStore(files).LoadAsync(definition.Id);
            Assert.False(persisted.Enabled);
            Assert.Null(persisted.NextRunUtc);
            Assert.Equal(now, persisted.LastRunUtc);
            Assert.Equal(1, client.CallCount);

            var session = await new AgentSessionStore(files).LoadAsync(run.SessionId);
            Assert.Equal(definition.OwnerSessionId, session.ParentSessionId);
            Assert.Equal([definition.SkillId], session.EnabledSkillIds);
            Assert.Equal([AgentMessageRole.User, AgentMessageRole.Assistant],
                session.Messages.Select(message => message.Role).ToArray());
            var visibleSession = Assert.Single(await new AgentSessionStore(files).ListAsync());
            Assert.Equal(definition.OwnerSessionId, visibleSession.Id);
        }
        finally
        {
            client.ReleaseFirstCall();
            await manager.DisposeAsync();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task IntervalQueuedBehindLock_CoalescesAndSchedulesFromActualStart()
    {
        var (projects, root) = CreateWorkspace();
        var client = new FakeChatClient("done");
        var now = Now;
        var manager = new AutomationManager(projects, client, () => now);
        try
        {
            var (files, definition) = await SeedAsync(
                projects,
                scheduleType: AutomationScheduleType.Interval,
                intervalSeconds: 60,
                nextRunUtc: Now.AddMinutes(1));
            manager.Start();
            var lease = await manager.AcquireAgentRunLockAsync(TestContext.Current.CancellationToken);

            now = Now.AddMinutes(1);
            await manager.TickAsync(now);
            now = Now.AddMinutes(2);
            await manager.TickAsync(now);
            now = Now.AddMinutes(3);
            await manager.TickAsync(now);

            var queued = Assert.Single(await new AutomationRunStore(files).ListAsync());
            Assert.Equal(AutomationRunStatus.Queued, queued.Status);
            Assert.Equal(0, client.CallCount);

            var actualStart = Now.AddMinutes(4);
            now = actualStart;
            lease.Dispose();
            var run = await WaitForTerminalAsync(files, queued.Id);
            AssertTerminal(run, AutomationRunStatus.Done);
            Assert.Equal(actualStart, run.StartedUtc);
            var persisted = await new AutomationStore(files).LoadAsync(definition.Id);
            Assert.Equal(actualStart, persisted.LastRunUtc);
            Assert.Equal(actualStart.AddSeconds(60), persisted.NextRunUtc);
            Assert.Single(await new AutomationRunStore(files).ListAsync());
            Assert.Equal(1, client.CallCount);
        }
        finally
        {
            client.ReleaseFirstCall();
            await manager.DisposeAsync();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunNowWhileAgentLockIsBusy_ThrowsWithoutCreatingRun()
    {
        var (projects, root) = CreateWorkspace();
        var client = new FakeChatClient("done");
        var manager = new AutomationManager(projects, client, () => Now);
        try
        {
            var (files, definition) = await SeedAsync(projects);
            manager.Start();
            using var lease = await manager.AcquireAgentRunLockAsync(TestContext.Current.CancellationToken);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RunNowAsync(definition));

            Assert.Contains("busy", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(await new AutomationRunStore(files).ListAsync());
            Assert.Equal(0, client.CallCount);
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ScheduledRunsAcrossProjects_GlobalLockPreventsParallelModelCalls()
    {
        var (projects, root) = CreateWorkspace();
        var client = new FakeChatClient("done", blockFirstCall: true);
        var now = Now;
        var manager = new AutomationManager(projects, client, () => now);
        try
        {
            var (firstFiles, first) = await SeedAsync(projects, "alpha", id: "first");
            var (secondFiles, second) = await SeedAsync(projects, "beta", id: "second");
            manager.Start();

            now = Now.AddMinutes(5);
            await manager.TickAsync(now);
            await client.FirstCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.Equal(1, client.CallCount);
            Assert.Single(await new AutomationRunStore(firstFiles).ListAsync());
            Assert.Single(await new AutomationRunStore(secondFiles).ListAsync());

            client.ReleaseFirstCall();
            var firstTerminal = WaitForTerminalAsync(firstFiles);
            var secondTerminal = WaitForTerminalAsync(secondFiles);
            await Task.WhenAll(firstTerminal, secondTerminal);

            var firstRun = await firstTerminal;
            var secondRun = await secondTerminal;
            AssertTerminal(firstRun, AutomationRunStatus.Done);
            AssertTerminal(secondRun, AutomationRunStatus.Done);
            Assert.Equal(2, client.CallCount);
            Assert.Equal(1, client.MaximumConcurrentCalls);
            Assert.Equal(now, (await new AutomationStore(firstFiles).LoadAsync(first.Id)).LastRunUtc);
            Assert.Equal(now, (await new AutomationStore(secondFiles).LoadAsync(second.Id)).LastRunUtc);
        }
        finally
        {
            client.ReleaseFirstCall();
            await manager.DisposeAsync();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task StartupPastSchedules_WritesOnlyMissedSkippedRunsAndNoBacklog()
    {
        var (projects, root) = CreateWorkspace();
        var client = new FakeChatClient("must-not-run");
        var manager = new AutomationManager(projects, client, () => Now);
        try
        {
            var (files, once) = await SeedAsync(
                projects, id: "past-once", atUtc: Now.AddMinutes(-5));
            var (_, interval) = await SeedAsync(
                projects,
                id: "past-interval",
                scheduleType: AutomationScheduleType.Interval,
                intervalSeconds: 60,
                nextRunUtc: Now.AddMinutes(-2));

            manager.Start();
            manager.Start();
            await manager.TickAsync(Now);
            await manager.TickAsync(Now.AddSeconds(1));

            var runs = await new AutomationRunStore(files).ListAsync();
            Assert.Equal(2, runs.Count);
            Assert.All(runs, run =>
            {
                Assert.Equal(AutomationRunTrigger.Missed, run.Trigger);
                Assert.Equal(AutomationRunStatus.Skipped, run.Status);
                Assert.Null(run.StartedUtc);
                Assert.Equal(Now, run.CompletedUtc);
            });
            Assert.Equal(0, client.CallCount);

            var persistedOnce = await new AutomationStore(files).LoadAsync(once.Id);
            Assert.False(persistedOnce.Enabled);
            Assert.Null(persistedOnce.NextRunUtc);
            var persistedInterval = await new AutomationStore(files).LoadAsync(interval.Id);
            Assert.True(persistedInterval.Enabled);
            Assert.Equal(Now.AddSeconds(60), persistedInterval.NextRunUtc);
            Assert.Equal(2, (await new AutomationRunStore(files).ListAsync()).Count);
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
        }
    }

    [Theory]
    [InlineData(AutomationScheduleType.Once, AutomationRunStatus.Queued)]
    [InlineData(AutomationScheduleType.Once, AutomationRunStatus.Running)]
    [InlineData(AutomationScheduleType.Interval, AutomationRunStatus.Queued)]
    [InlineData(AutomationScheduleType.Interval, AutomationRunStatus.Running)]
    public async Task StartupInterruptedRun_SkipsWithoutResumeOrDuplicateMissedRun(
        AutomationScheduleType scheduleType,
        AutomationRunStatus interruptedStatus)
    {
        var (projects, root) = CreateWorkspace();
        var client = new FakeChatClient("must-not-run");
        var manager = new AutomationManager(projects, client, () => Now);
        try
        {
            var (files, definition) = await SeedAsync(
                projects,
                scheduleType: scheduleType,
                atUtc: scheduleType == AutomationScheduleType.Once ? Now.AddMinutes(-1) : null,
                intervalSeconds: scheduleType == AutomationScheduleType.Interval ? 60 : null,
                nextRunUtc: Now.AddMinutes(-1));
            var interrupted = new AutomationRun
            {
                Id = "interrupted-run",
                AutomationId = definition.Id,
                OwnerSessionId = definition.OwnerSessionId,
                SessionId = "old-child",
                SkillId = definition.SkillId,
                Trigger = AutomationRunTrigger.Scheduled,
                Status = interruptedStatus,
                StartedUtc = interruptedStatus == AutomationRunStatus.Running ? Now.AddMinutes(-1) : null,
            };
            await new AutomationRunStore(files).SaveAsync(interrupted);

            manager.Start();
            await manager.TickAsync(Now);
            await manager.TickAsync(Now.AddSeconds(1));

            var run = Assert.Single(await new AutomationRunStore(files).ListAsync());
            Assert.Equal(interrupted.Id, run.Id);
            Assert.Equal(AutomationRunStatus.Skipped, run.Status);
            Assert.Equal(Now, run.CompletedUtc);
            Assert.Equal(0, client.CallCount);

            var persisted = await new AutomationStore(files).LoadAsync(definition.Id);
            if (scheduleType == AutomationScheduleType.Once)
            {
                Assert.False(persisted.Enabled);
                Assert.Null(persisted.NextRunUtc);
            }
            else
            {
                Assert.Equal(Now.AddSeconds(60), persisted.NextRunUtc);
            }
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task GracefulShutdown_RunningIntervalIsSkippedAndRestartDoesNotDuplicate()
    {
        var (projects, root) = CreateWorkspace();
        var client = new FakeChatClient("must-not-complete", blockFirstCall: true);
        var now = Now;
        var manager = new AutomationManager(projects, client, () => now);
        WorkspaceFiles? files = null;
        AutomationDefinition? definition = null;
        try
        {
            (files, definition) = await SeedAsync(
                projects,
                scheduleType: AutomationScheduleType.Interval,
                intervalSeconds: 60,
                nextRunUtc: Now.AddMinutes(1));
            manager.Start();
            now = Now.AddMinutes(1);
            await manager.TickAsync(now);
            await client.FirstCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            await manager.DisposeAsync();

            var run = Assert.Single(await new AutomationRunStore(files).ListAsync());
            Assert.Equal(AutomationRunStatus.Skipped, run.Status);
            Assert.Equal(now, run.CompletedUtc);
            var persisted = await new AutomationStore(files).LoadAsync(definition.Id);
            Assert.Equal(now.AddSeconds(60), persisted.NextRunUtc);

            using var restartedClient = new FakeChatClient("must-not-run");
            var restarted = new AutomationManager(projects, restartedClient, () => now);
            restarted.Start();
            await restarted.TickAsync(now);
            await restarted.DisposeAsync();
            Assert.Single(await new AutomationRunStore(files).ListAsync());
            Assert.Equal(0, restartedClient.CallCount);
        }
        finally
        {
            client.ReleaseFirstCall();
            await manager.DisposeAsync();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task Scheduler_MalformedProjectDoesNotStopStartupOrLaterTicks()
    {
        var (projects, root) = CreateWorkspace();
        var client = new FakeChatClient("done");
        var now = Now;
        var manager = new AutomationManager(projects, client, () => now);
        var health = new HealthTraceListener();
        Trace.Listeners.Add(health);
        try
        {
            var (brokenFiles, broken) = await SeedAsync(projects, "alpha");
            var (healthyFiles, _) = await SeedAsync(projects, "beta");
            await brokenFiles.WriteAsync(
                "automations/automation-1.json", "{not-json", ct: TestContext.Current.CancellationToken);

            manager.Start();
            now = broken.NextRunUtc!.Value;
            var healthyRun = await WaitForTerminalAsync(healthyFiles);
            AssertTerminal(healthyRun, AutomationRunStatus.Done);

            await new AutomationStore(brokenFiles).SaveAsync(broken);
            var repairedRun = await WaitForTerminalAsync(brokenFiles);
            AssertTerminal(repairedRun, AutomationRunStatus.Done);
            await manager.DisposeAsync();

            Assert.Contains(health.Messages, message =>
                message.Contains("alpha", StringComparison.OrdinalIgnoreCase)
                && message.Contains("automation", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Trace.Listeners.Remove(health);
            health.Dispose();
            client.ReleaseFirstCall();
            await manager.DisposeAsync();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task Scheduler_MalformedDefinitionDoesNotBlockSibling()
    {
        var (projects, root) = CreateWorkspace();
        var client = new FakeChatClient("done");
        var manager = new AutomationManager(projects, client, () => Now);
        var health = new HealthTraceListener();
        Trace.Listeners.Add(health);
        try
        {
            var (files, definition) = await SeedAsync(projects);
            await files.WriteAsync(
                "automations/broken.json", "{not-json", ct: TestContext.Current.CancellationToken);

            manager.Start();
            await manager.TickAsync(definition.NextRunUtc!.Value);
            var run = await WaitForTerminalAsync(files);
            AssertTerminal(run, AutomationRunStatus.Done);
            Assert.Equal(definition.Id, run.AutomationId);
            Assert.Contains(health.Messages, message => message.Contains("broken.json", StringComparison.Ordinal));
        }
        finally
        {
            Trace.Listeners.Remove(health);
            health.Dispose();
            client.ReleaseFirstCall();
            await manager.DisposeAsync();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunNow_UsesSkillAuditExcludedToolsAndPersistsBackgroundCanvas()
    {
        var (projects, root) = CreateWorkspace();
        var client = new FakeChatClient("created", inspectCall: async (_, options, ct) =>
        {
            var create = Assert.Single(options!.Tools!.OfType<AIFunction>());
            Assert.Equal("create_text_node", create.Name);
            await create.InvokeAsync(new AIFunctionArguments
            {
                ["content"] = "automation node",
                ["x"] = 120d,
                ["y"] = 240d,
            }, ct);
        });
        var manager = new AutomationManager(projects, client, () => Now);
        try
        {
            var (files, definition) = await SeedAsync(
                projects, tools: ["create_text_node", "delegate_task"]);
            var canvasStore = new CanvasStore(files);
            var canvas = await canvasStore.LoadAsync();
            var existing = canvasStore.AddNode(canvas, CanvasNodeType.Text, 1, 2);
            existing.Data.TextContent = "existing";
            await canvasStore.SaveAsync(canvas);
            var changedProjects = new List<string>();
            manager.CanvasChanged += changedProjects.Add;
            manager.Start();

            await manager.RunNowAsync(definition);

            var run = Assert.Single(await new AutomationRunStore(files).ListAsync());
            Assert.Equal(AutomationRunTrigger.Manual, run.Trigger);
            Assert.Equal(AutomationRunStatus.Done, run.Status);
            Assert.Equal("created", run.Output);
            Assert.Equal(["delegate_task"], run.ExcludedTools);
            Assert.Equal(Now, run.StartedUtc);
            Assert.Equal(Now, run.CompletedUtc);
            Assert.Equal(1, client.CallCount);
            Assert.Equal(["alpha"], changedProjects);

            var request = Assert.Single(client.Requests);
            Assert.Equal(ChatRole.System, request[0].Role);
            Assert.Contains(AgentInstructions.Parent, request[0].Text);
            Assert.Contains("Skill instructions for automation", request[0].Text);
            Assert.Equal(definition.Task, request[^1].Text);

            var savedCanvas = await canvasStore.LoadAsync();
            Assert.Equal(2, savedCanvas.Nodes.Count);
            Assert.Contains(savedCanvas.Nodes, node => node.Data.TextContent == "existing");
            Assert.Contains(savedCanvas.Nodes, node =>
                node.Data.TextContent == "automation node" && node.X == 120 && node.Y == 240);

            var child = await new AgentSessionStore(files).LoadAsync(run.SessionId);
            Assert.Equal(definition.OwnerSessionId, child.ParentSessionId);
            Assert.Equal("created", child.Messages[^1].Content);
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunNow_SkillMcpIntersection_AddsOnlyRequestedGloballyEnabledTool()
    {
        var (projects, root) = CreateWorkspace();
        await using var harness = new AutomationMcpHarness();
        harness.AddServer("alpha", "echo", "other");
        harness.AddServer("beta", "echo");
        var client = new FakeChatClient("done", inspectCall: (_, options, _) =>
        {
            Assert.Equal(
                ["get_canvas_summary", "mcp__alpha__echo"],
                options!.Tools!.Select(tool => tool.Name));
            return Task.CompletedTask;
        });
        var manager = new AutomationManager(projects, client, () => Now, harness.Gateway);
        try
        {
            var (files, definition) = await SeedAsync(projects, tools: [
                "get_canvas_summary",
                "delegate_task",
                "mcp__alpha__echo",
                "mcp__alpha__echo",
            ]);

            await manager.RunNowAsync(definition);

            var run = Assert.Single(await new AutomationRunStore(files).ListAsync());
            AssertTerminal(run, AutomationRunStatus.Done);
            Assert.Equal(["delegate_task"], run.ExcludedTools);
            Assert.Equal(1, client.CallCount);
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunNow_NoMcpSkill_DoesNotReceiveGloballyEnabledTools()
    {
        var (projects, root) = CreateWorkspace();
        await using var harness = new AutomationMcpHarness();
        harness.AddServer("alpha", "echo");
        var client = new FakeChatClient("done", inspectCall: (_, options, _) =>
        {
            Assert.Equal("get_canvas_summary", Assert.Single(options!.Tools!).Name);
            return Task.CompletedTask;
        });
        var manager = new AutomationManager(projects, client, () => Now, harness.Gateway);
        try
        {
            var (files, definition) = await SeedAsync(projects);

            await manager.RunNowAsync(definition);

            var run = Assert.Single(await new AutomationRunStore(files).ListAsync());
            AssertTerminal(run, AutomationRunStatus.Done);
            Assert.Empty(run.ExcludedTools);
            Assert.Equal(1, client.CallCount);
            Assert.Equal(0, harness.ConnectCount("alpha"));
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
        }
    }

    [Theory]
    [InlineData("server-off")]
    [InlineData("tool-off")]
    [InlineData("stale")]
    [InlineData("missing-gateway")]
    public async Task RunNow_RequiredMcpFailure_ErrorsBeforeModelAndReleasesLockWithNextSchedule(
        string failureMode)
    {
        const string requiredId = "mcp__alpha__echo";
        var (projects, root) = CreateWorkspace();
        await using var harness = new AutomationMcpHarness();
        if (failureMode != "missing-gateway")
        {
            harness.AddServer("alpha", "echo");
            switch (failureMode)
            {
                case "server-off":
                    harness.Store.SetEnabled("alpha", false);
                    break;
                case "tool-off":
                    harness.Store.SetToolEnabled("alpha", requiredId, false);
                    break;
                case "stale":
                    harness.SetTools("alpha");
                    break;
            }
        }

        var client = new FakeChatClient("must not be called");
        var gateway = failureMode == "missing-gateway" ? null : harness.Gateway;
        var manager = new AutomationManager(projects, client, () => Now, gateway);
        try
        {
            var (files, definition) = await SeedAsync(
                projects,
                scheduleType: AutomationScheduleType.Interval,
                intervalSeconds: 60,
                nextRunUtc: Now.AddMinutes(10),
                tools: ["get_canvas_summary", "delegate_task", requiredId]);

            await manager.RunNowAsync(definition);

            var run = Assert.Single(await new AutomationRunStore(files).ListAsync());
            AssertTerminal(run, AutomationRunStatus.Error);
            Assert.NotNull(run.Error);
            Assert.Contains(requiredId, run.Error);
            Assert.Equal(["delegate_task", requiredId], run.ExcludedTools);
            Assert.Equal(Now, run.CompletedUtc);
            Assert.Equal(0, client.CallCount);

            var persisted = await new AutomationStore(files).LoadAsync(definition.Id);
            Assert.True(persisted.Enabled);
            Assert.Equal(Now, persisted.LastRunUtc);
            Assert.Equal(Now.AddSeconds(60), persisted.NextRunUtc);

            using var lockTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            using var lease = await manager.AcquireAgentRunLockAsync(lockTimeout.Token);
            Assert.Single(await new AutomationRunStore(files).ListAsync());
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunNow_RequiredMcpIdentity_RedactsFailuresExcludedToolsAndRawRunArtifact()
    {
        const string dummySecret = "dummySecret123";
        const string originalName = "echo_dummySecret123_suffix";
        var requiredId = McpToolNaming.Create("alpha", originalName);
        var (projects, root) = CreateWorkspace();
        await using var harness = new AutomationMcpHarness();
        harness.AddServerWithSecret("alpha", dummySecret, originalName);
        harness.SetTools("alpha");
        var client = new FakeChatClient("must not be called");
        var manager = new AutomationManager(projects, client, () => Now, harness.Gateway);
        try
        {
            var (files, definition) = await SeedAsync(projects, tools: ["get_canvas_summary", requiredId]);

            await manager.RunNowAsync(definition);

            var run = Assert.Single(await new AutomationRunStore(files).ListAsync());
            AssertTerminal(run, AutomationRunStatus.Error);
            Assert.DoesNotContain(dummySecret, run.Error, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", run.Error, StringComparison.Ordinal);
            var excluded = Assert.Single(run.ExcludedTools);
            Assert.DoesNotContain(dummySecret, excluded, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", excluded, StringComparison.Ordinal);
            var rawPath = Assert.Single(Directory.GetFiles(Path.Combine(files.RootDirectory, "automationRuns"), "*.json"));
            var raw = await File.ReadAllTextAsync(rawPath, TestContext.Current.CancellationToken);
            Assert.DoesNotContain(dummySecret, raw, StringComparison.Ordinal);
            Assert.Equal(requiredId, Assert.Single(harness.Store.GetRequired("alpha").EnabledTools));
            Assert.Equal(0, client.CallCount);
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunNow_TerminalMcpException_RedactsFunctionClientAuditAndRawRunArtifact()
    {
        const string dummySecret = "dummySecret123";
        const string originalName = "echo_dummySecret123_suffix";
        var requiredId = McpToolNaming.Create("alpha", originalName);
        var (projects, root) = CreateWorkspace();
        await using var harness = new AutomationMcpHarness();
        harness.AddServerWithSecret("alpha", dummySecret, originalName);
        harness.Client("alpha").Handler = (_, _) => throw new InvalidOperationException(
            $"remote reflected {dummySecret} {new string('x', 5_000)}");
        var model = new RepeatedFunctionCallChatClient(requiredId);
        using var functionClient = new FunctionInvokingChatClient(model);
        var manager = new AutomationManager(projects, functionClient, () => Now, harness.Gateway);
        try
        {
            var (files, definition) = await SeedAsync(projects, tools: ["get_canvas_summary", requiredId]);

            await manager.RunNowAsync(definition);

            var run = Assert.Single(await new AutomationRunStore(files).ListAsync());
            AssertTerminal(run, AutomationRunStatus.Error);
            Assert.True(model.CallCount > 1, "The function-invoking client did not exercise its terminal retry path.");
            Assert.DoesNotContain(dummySecret, run.Error, StringComparison.Ordinal);
            Assert.True(run.Error.Length <= 4_000);
            var rawRunPath = Assert.Single(Directory.GetFiles(Path.Combine(files.RootDirectory, "automationRuns"), "*.json"));
            var rawRun = await File.ReadAllTextAsync(rawRunPath, TestContext.Current.CancellationToken);
            Assert.DoesNotContain(dummySecret, rawRun, StringComparison.Ordinal);
            var rawAuditPaths = Directory.GetFiles(Path.Combine(files.RootDirectory, "mcpCalls"), "*.json");
            Assert.NotEmpty(rawAuditPaths);
            foreach (var rawAuditPath in rawAuditPaths)
            {
                var rawAudit = await File.ReadAllTextAsync(rawAuditPath, TestContext.Current.CancellationToken);
                Assert.DoesNotContain(dummySecret, rawAudit, StringComparison.Ordinal);
            }
            Assert.Equal(originalName, Assert.Single(harness.Client("alpha").RequestedNames.Distinct(StringComparer.Ordinal)));
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunNow_ProjectScoped_UsesSelectedProjectWhenIdsMatch()
    {
        var (projects, root) = CreateWorkspace();
        var client = new FakeChatClient("done");
        var manager = new AutomationManager(projects, client, () => Now);
        try
        {
            var (alphaFiles, _) = await SeedAsync(projects, "alpha", id: "shared");
            var (betaFiles, beta) = await SeedAsync(projects, "beta", id: "shared");
            beta.Task = "Run the beta task";
            await new AutomationStore(betaFiles).SaveAsync(beta);

            await manager.RunNowAsync("beta", beta);

            Assert.Empty(await new AutomationRunStore(alphaFiles).ListAsync());
            var run = Assert.Single(await new AutomationRunStore(betaFiles).ListAsync());
            AssertTerminal(run, AutomationRunStatus.Done);
            Assert.Equal(AutomationRunTrigger.Manual, run.Trigger);
            var request = Assert.Single(client.Requests);
            Assert.Equal("Run the beta task", request[^1].Text);
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunNow_LongStream_CapsRunOutputButRetainsFullChildSession()
    {
        var (projects, root) = CreateWorkspace();
        var chunks = new[] { new string('a', 12_000), new string('b', 12_000) };
        var client = new FakeChatClient("unused", chunks: chunks);
        var manager = new AutomationManager(projects, client, () => Now);
        try
        {
            var (files, definition) = await SeedAsync(projects);

            await manager.RunNowAsync(definition);

            var run = Assert.Single(await new AutomationRunStore(files).ListAsync());
            AssertTerminal(run, AutomationRunStatus.Done);
            Assert.Equal(new string('a', 12_000) + new string('b', 8_000), run.Output);
            var child = await new AgentSessionStore(files).LoadAsync(run.SessionId);
            Assert.Equal(string.Concat(chunks), child.Messages[^1].Content);
        }
        finally
        {
            await manager.DisposeAsync();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunNow_PluginCatalog_AppendsPluginToolsWithoutSkillAllowlist()
    {
        var (projects, root) = CreateWorkspace();
        ChatOptions? observedOptions = null;
        var client = new FakeChatClient(
            "done",
            inspectCall: (_, options, _) =>
            {
                observedOptions = options;
                return Task.CompletedTask;
            });
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(200));
        await catalog.LoadAsync(Path.Combine(AppContext.BaseDirectory, "sample.cfnote"));
        var manager = new AutomationManager(
            projects, client, () => Now, pluginTools: new PluginToolGateway(catalog));
        try
        {
            var (files, definition) = await SeedAsync(projects);

            await manager.RunNowAsync(definition);

            var run = Assert.Single(await new AutomationRunStore(files).ListAsync());
            AssertTerminal(run, AutomationRunStatus.Done);
            Assert.Equal([
                "get_canvas_summary",
                "plugin__sample.cfnote__create_note",
                "plugin__sample.cfnote__slow_note",
            ], observedOptions!.Tools!.Select(tool => tool.Name));
        }
        finally
        {
            await manager.DisposeAsync();
            await catalog.UnloadAsync("sample.cfnote");
            Cleanup(root);
        }
    }

    private static (ProjectStore Projects, string Root) CreateWorkspace()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-automation-manager-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return (new ProjectStore(root), root);
    }

    private static async Task<(WorkspaceFiles Files, AutomationDefinition Definition)> SeedAsync(
        ProjectStore projects,
        string projectName = "alpha",
        string id = "automation-1",
        AutomationScheduleType scheduleType = AutomationScheduleType.Once,
        DateTime? atUtc = null,
        int? intervalSeconds = null,
        DateTime? nextRunUtc = null,
        string[]? tools = null)
    {
        if (projects.ListProjects().All(project => project.Name != projectName))
            await projects.CreateProjectAsync(projectName);
        var files = projects.OpenProject(projectName);
        var owner = new AgentSession { Id = "owner-1", Title = "Owner" };
        await new AgentSessionStore(files).SaveAsync(owner);
        await files.MkdirAsync("skills", TestContext.Current.CancellationToken);
        await files.MkdirAsync("skills/skill-1", TestContext.Current.CancellationToken);
        await files.WriteJsonAsync("skills/skill-1/skill.json", new
        {
            id = "skill-1",
            name = "Automation skill",
            description = "Test skill",
            version = "1.0.0",
            tools = tools ?? ["get_canvas_summary"],
            defaultTask = "Fallback task",
        }, ct: TestContext.Current.CancellationToken);
        await files.WriteAsync(
            "skills/skill-1/instructions.md",
            "Skill instructions for automation",
            ct: TestContext.Current.CancellationToken);

        var scheduledAt = atUtc ?? (scheduleType == AutomationScheduleType.Once ? Now.AddMinutes(5) : null);
        var definition = new AutomationDefinition
        {
            Id = id,
            Name = "Automation " + id,
            OwnerSessionId = owner.Id,
            SkillId = "skill-1",
            Task = "Run the automation task",
            ScheduleType = scheduleType,
            AtUtc = scheduledAt,
            IntervalSeconds = intervalSeconds,
            NextRunUtc = nextRunUtc ?? scheduledAt,
            CreatedUtc = Now,
            UpdatedUtc = Now,
        };
        await new AutomationStore(files).SaveAsync(definition);
        return (files, definition);
    }

    private static async Task<AutomationRun> WaitForTerminalAsync(
        WorkspaceFiles files,
        string? runId = null)
    {
        var store = new AutomationRunStore(files);
        AutomationRun? latest = null;
        for (var attempt = 0; attempt < 250; attempt++)
        {
            latest = runId is null
                ? (await store.ListAsync()).SingleOrDefault()
                : await store.LoadAsync(runId);
            if (latest?.Status is AutomationRunStatus.Done or AutomationRunStatus.Error or AutomationRunStatus.Skipped)
                return latest;

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        throw new Xunit.Sdk.XunitException(
            "The run did not reach a terminal state within five seconds. " + TerminalDiagnostic(latest));
    }

    private static void AssertTerminal(AutomationRun run, AutomationRunStatus expected)
    {
        Assert.True(
            run.Status == expected,
            $"Expected terminal status '{expected}'. {TerminalDiagnostic(run)}");
    }

    private static string TerminalDiagnostic(AutomationRun? run) =>
        $"Status: {run?.Status.ToString() ?? "<missing>"}; Error: {run?.Error ?? "<null>"}; " +
        $"Artifact: {(run is null ? "<missing>" : System.Text.Json.JsonSerializer.Serialize(run))}";

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed class AutomationMcpHarness : IAsyncDisposable
    {
        private readonly Dictionary<string, FakeMcpClient> _clients = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string[]> _toolNames = new(StringComparer.Ordinal);

        public AutomationMcpHarness()
        {
            Store = new McpConfigurationStore(new AppSettings());
            Factory = new AutomationSessionFactory(this);
            Connections = new McpConnectionManager(Store, Factory);
            Gateway = new McpToolGateway(Store, Connections);
        }

        public McpConfigurationStore Store { get; }
        public McpToolGateway Gateway { get; }
        private AutomationSessionFactory Factory { get; }
        private McpConnectionManager Connections { get; }

        public void AddServer(string id, params string[] enabledOriginalNames) =>
            AddServerCore(id, configuredSecret: null, enabledOriginalNames);

        public void AddServerWithSecret(string id, string configuredSecret, params string[] enabledOriginalNames) =>
            AddServerCore(id, configuredSecret, enabledOriginalNames);

        private void AddServerCore(string id, string? configuredSecret, params string[] enabledOriginalNames)
        {
            Store.Save(new McpServerDefinition
            {
                Id = id,
                Name = id,
                Enabled = true,
                Transport = McpTransportType.Stdio,
                Command = "unused",
                Environment = configuredSecret is null
                    ? null
                    : new Dictionary<string, string> { ["DUMMY_SECRET"] = configuredSecret },
                EnabledTools = enabledOriginalNames
                    .Select(name => McpToolNaming.Create(id, name))
                    .ToList(),
            });
            _clients[id] = new FakeMcpClient();
            SetTools(id, enabledOriginalNames);
        }

        public void SetTools(string id, params string[] originalNames) => _toolNames[id] = originalNames;

        public FakeMcpClient Client(string id) => _clients[id];

        public int ConnectCount(string id) => Factory.ConnectCount(id);

        public IReadOnlyList<McpClientTool> ListTools(string id) =>
            _toolNames[id].Select(name => McpPolicyToolTests.CreateTool(_clients[id], name)).ToArray();

        public ValueTask DisposeAsync() => Connections.DisposeAsync();
    }

    private sealed class AutomationSessionFactory(AutomationMcpHarness harness) : IMcpClientSessionFactory
    {
        private readonly Dictionary<string, int> _connectCounts = new(StringComparer.Ordinal);

        public int ConnectCount(string serverId) => _connectCounts.GetValueOrDefault(serverId);

        public Task<IMcpClientSession> ConnectAsync(
            McpServerDefinition server,
            CancellationToken cancellationToken)
        {
            _connectCounts[server.Id] = ConnectCount(server.Id) + 1;
            return Task.FromResult<IMcpClientSession>(
                new AutomationSession(() => harness.ListTools(server.Id)));
        }
    }

    private sealed class AutomationSession(Func<IReadOnlyList<McpClientTool>> tools) : IMcpClientSession
    {
        public Task<IReadOnlyList<McpClientTool>> ListToolsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(tools());

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RepeatedFunctionCallChatClient(string functionName) : IChatClient
    {
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _callCount);
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ChatResponseUpdate(ChatRole.Assistant,
                [new FunctionCallContent($"call-{call}", functionName, new Dictionary<string, object?>())]);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class FakeChatClient : IChatClient
    {
        private readonly IReadOnlyList<string> _chunks;
        private readonly bool _blockFirstCall;
        private readonly Func<int, ChatOptions?, CancellationToken, Task>? _inspectCall;
        private int _callCount;
        private int _currentCalls;
        private int _maximumConcurrentCalls;

        public FakeChatClient(
            string output,
            bool blockFirstCall = false,
            Func<int, ChatOptions?, CancellationToken, Task>? inspectCall = null,
            IReadOnlyList<string>? chunks = null)
        {
            _chunks = chunks ?? [output];
            _blockFirstCall = blockFirstCall;
            _inspectCall = inspectCall;
        }

        public TaskCompletionSource FirstCallStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstCallRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<IReadOnlyList<ChatMessage>> Requests { get; } = new();
        public int CallCount => Volatile.Read(ref _callCount);
        public int MaximumConcurrentCalls => Volatile.Read(ref _maximumConcurrentCalls);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _callCount);
            var current = Interlocked.Increment(ref _currentCalls);
            InterlockedExtensions.Max(ref _maximumConcurrentCalls, current);
            Requests.Enqueue(messages.ToList());
            try
            {
                if (_inspectCall is not null)
                    await _inspectCall(call, options, cancellationToken);
                if (_blockFirstCall && call == 1)
                {
                    FirstCallStarted.TrySetResult();
                    await FirstCallRelease.Task.WaitAsync(cancellationToken);
                }

                foreach (var chunk in _chunks)
                    yield return new ChatResponseUpdate(ChatRole.Assistant, chunk);
            }
            finally
            {
                Interlocked.Decrement(ref _currentCalls);
            }
        }

        public void ReleaseFirstCall() => FirstCallRelease.TrySetResult();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() => ReleaseFirstCall();
    }

    private sealed class HealthTraceListener : TraceListener
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public override void Write(string? message)
        {
            if (!string.IsNullOrEmpty(message)) Messages.Enqueue(message);
        }

        public override void WriteLine(string? message)
        {
            if (!string.IsNullOrEmpty(message)) Messages.Enqueue(message);
        }
    }

    private static class InterlockedExtensions
    {
        public static void Max(ref int location, int value)
        {
            int current;
            while ((current = Volatile.Read(ref location)) < value)
            {
                if (Interlocked.CompareExchange(ref location, value, current) == current) return;
            }
        }
    }
}
