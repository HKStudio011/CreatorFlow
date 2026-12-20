using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Skills;
using CreatorFlow.Core.Storyboard;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using CreatorFlow.Test.Plugins;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace CreatorFlow.Test.ExternalMcp;

public sealed class ExternalAgentServiceTests
{
    private const string ValidToken = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string ProviderSecret = "provider-secret-must-not-leak";
    private const string ValidStoryboardJson = """
        {"title":"Phố cổ buổi sáng","shots":[{"title":"Mở đầu","description":"Nắng trên mái ngói","prompt":"Old town at sunrise","durationSeconds":5}]}
        """;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    [Fact]
    public async Task StartAgentTask_RealFunctionCallingParent_CreatesOneTextNodeAndNotifiesAfterSave()
    {
        var parentCalls = 0;
        await using var harness = new Harness((_, _, ct) => ParentStream());
        await harness.CreateProjectAsync("Project-A");
        await harness.CreateProjectAsync("Project-B");
        await harness.SeedSkillAsync("Project-A", "canvas-skill", ["create_text_node"]);
        harness.AllowAgent("Project-A", enabledSkillIds: ["canvas-skill"]);
        var notifications = new List<(string ProjectName, int SavedNodeCount)>();
        harness.Automation.CanvasChanged += projectName =>
        {
            var path = Path.Combine(harness.ProjectDirectory(projectName), "canvas.json");
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            notifications.Add((projectName, json.RootElement.GetProperty("nodes").GetArrayLength()));
        };

        var startedJson = await harness.Tools.StartAgentTaskAsync(
            "project-a", "Create one text node", ["canvas-skill"],
            cancellationToken: TestContext.Current.CancellationToken);
        var taskId = ParseTaskId(startedJson);
        var task = await harness.WaitForTerminalAsync("Project-A", taskId);

        Assert.Equal(ExternalTaskStatus.Done, task.Status);
        Assert.Equal("parent complete", task.Output);
        Assert.NotNull(task.SessionId);
        var canvas = await harness.LoadCanvasAsync("Project-A");
        var node = Assert.Single(canvas.Nodes);
        Assert.Equal("created-by-parent", node.Data.TextContent);
        Assert.Equal(12, node.X);
        Assert.Equal(34, node.Y);
        Assert.Empty((await harness.LoadCanvasAsync("Project-B")).Nodes);
        var notification = Assert.Single(notifications);
        Assert.Equal(("Project-A", 1), notification);
        var session = await new AgentSessionStore(harness.Files("Project-A")).LoadAsync(task.SessionId);
        Assert.Equal("canvas-skill", Assert.Single(session.EnabledSkillIds));
        Assert.Equal(2, parentCalls);

        async IAsyncEnumerable<ChatResponseUpdate> ParentStream(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref parentCalls) == 1)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                    [new FunctionCallContent(
                        "create-node-call",
                        "create_text_node",
                        new Dictionary<string, object?>
                        {
                            ["content"] = "created-by-parent",
                            ["x"] = 12,
                            ["y"] = 34,
                        })]);
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "parent complete");
            }

            await Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Host_StartAgentTask_SchemaAndOfficialCallPassSelectedSkills()
    {
        await using var harness = new Harness((_, _, ct) => TextStream("done", ct));
        await harness.CreateProjectAsync("project-a");
        await harness.SeedSkillAsync("project-a", "canvas-skill", ["create_text_node"]);
        await harness.SeedSkillAsync("project-a", "memory-skill", ["remember"]);
        harness.AllowAgent("project-a", enabledSkillIds: ["canvas-skill", "memory-skill"]);
        await using var host = new McpServerHost(
            harness.SettingsStore, harness.Projects, harness.Automation, new McpCertificateManager(), allowEphemeralPort: true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var endpoint = await host.StartAsync(timeout.Token);
        Assert.NotNull(endpoint);
        using var capture = new ToolsListCaptureHandler();
        using var httpClient = new HttpClient(capture);
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ValidToken);
        var transportOptions = new HttpClientTransportOptions
        {
            Endpoint = new Uri(endpoint.Url),
            TransportMode = HttpTransportMode.StreamableHttp,
            ConnectionTimeout = TimeSpan.FromSeconds(10),
        };
        await using var transport = new HttpClientTransport(
            transportOptions, httpClient, loggerFactory: null, ownsHttpClient: false);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);

        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        var agentTool = Assert.Single(tools, tool => tool.Name == "start_agent_task");
        var rawToolsList = Assert.IsType<string>(capture.RawToolsList);
        var rawData = Assert.Single(
            rawToolsList.Split('\n'), line => line.StartsWith("data:", StringComparison.Ordinal));
        using var rawJson = JsonDocument.Parse(rawData["data:".Length..].TrimStart());
        var rawTool = rawJson.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Single(tool => tool.GetProperty("name").GetString() == "start_agent_task");
        var rawSchema = rawTool.GetProperty("inputSchema");
        TestContext.Current.TestOutputHelper?.WriteLine($"Raw start_agent_task schema: {rawSchema.GetRawText()}");
        AssertAgentSkillSchema(rawSchema);
        AssertAgentSkillSchema(agentTool.JsonSchema);

        var called = await client.CallToolAsync(
            "start_agent_task",
            new Dictionary<string, object?>
            {
                ["projectName"] = "project-a",
                ["task"] = "inspect",
                ["skillIds"] = new[] { "canvas-skill" },
            },
            cancellationToken: timeout.Token);

        Assert.NotEqual(true, called.IsError);
        var resultText = Assert.IsType<TextContentBlock>(Assert.Single(called.Content)).Text ?? "";
        var task = await harness.WaitForTerminalAsync("project-a", ParseTaskId(resultText));
        Assert.Equal(ExternalTaskStatus.Done, task.Status);
        var request = Assert.Single(harness.Chat.Requests);
        Assert.Contains(request.Options!.Tools!, tool => tool.Name == "create_text_node");
        Assert.DoesNotContain(request.Options.Tools!, tool => tool.Name == "remember");
        var session = await new AgentSessionStore(harness.Files("project-a")).LoadAsync(task.SessionId!);
        Assert.Equal("canvas-skill", Assert.Single(session.EnabledSkillIds));
    }

    [Fact]
    public async Task StartDelegationTask_Storyboard_UsesReadOnlyChildAndLeavesPendingPreview()
    {
        await using var harness = new Harness((_, _, ct) => TextStream(ValidStoryboardJson, ct));
        await harness.CreateProjectAsync("project-a");
        harness.AllowAgent("project-a", delegation: true);

        var startedJson = await harness.Tools.StartDelegationTaskAsync(
            "project-a", "storyboard", "Create a storyboard",
            cancellationToken: TestContext.Current.CancellationToken);
        var task = await harness.WaitForTerminalAsync("project-a", ParseTaskId(startedJson));

        Assert.Equal(ExternalTaskStatus.Done, task.Status);
        Assert.Equal(ValidStoryboardJson, task.Output);
        Assert.NotNull(task.SessionId);
        Assert.NotNull(task.DelegationId);
        var files = harness.Files("project-a");
        var delegation = await new DelegationStore(files).LoadAsync(task.DelegationId);
        Assert.Equal(task.SessionId, delegation.ParentSessionId);
        Assert.Equal(DelegationPurpose.Storyboard, delegation.Purpose);
        var child = await new AgentSessionStore(files).LoadAsync(delegation.ChildSessionId);
        Assert.Equal(task.SessionId, child.ParentSessionId);
        var draft = Assert.Single(await new StoryboardStore(files).ListByParentAsync(task.SessionId));
        Assert.Equal(StoryboardStatus.Pending, draft.Status);
        Assert.Empty(draft.ValidationErrors);
        Assert.Empty((await harness.LoadCanvasAsync("project-a")).Nodes);
        var request = Assert.Single(harness.Chat.Requests);
        Assert.Equal(
            ["get_canvas_summary", "read_workspace_file", "recall"],
            request.Options!.Tools!.Select(tool => tool.Name).ToArray());
        Assert.DoesNotContain(request.Options.Tools!, tool => tool.Name.StartsWith("mcp__", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StartDelegationTask_ThirdDelegationForParentMessage_CreatesNoExtraChild()
    {
        await using var harness = new Harness((_, _, ct) => TextStream("must not run", ct));
        await harness.CreateProjectAsync("project-a");
        harness.AllowAgent("project-a", delegation: true);
        var files = harness.Files("project-a");
        var messageUtc = new DateTime(2026, 12, 12, 8, 0, 0, DateTimeKind.Utc);
        var parent = new AgentSession
        {
            Title = "External parent",
            Messages = [new AgentMessage
            {
                Role = AgentMessageRole.User,
                Content = "Latest request",
                TimestampUtc = messageUtc,
            }],
        };
        var sessions = new AgentSessionStore(files);
        await sessions.SaveAsync(parent);
        var delegations = new DelegationStore(files);
        await delegations.SaveAsync(new DelegationRecord
        {
            Id = "repair-root",
            ParentSessionId = parent.Id,
            ParentMessageUtc = messageUtc,
            ChildSessionId = "existing-child-1",
            Task = "first",
            Status = DelegationStatus.Done,
        });
        await delegations.SaveAsync(new DelegationRecord
        {
            ParentSessionId = parent.Id,
            ParentMessageUtc = messageUtc,
            ChildSessionId = "existing-child-2",
            Task = "second",
            Status = DelegationStatus.Done,
        });

        var startedJson = await harness.Tools.StartDelegationTaskAsync(
            "project-a", "general", "third", "repair-root",
            TestContext.Current.CancellationToken);
        var task = await harness.WaitForTerminalAsync("project-a", ParseTaskId(startedJson));

        Assert.Equal(ExternalTaskStatus.Error, task.Status);
        Assert.Equal("External task failed.", task.Error);
        Assert.Equal(2, (await delegations.ListByParentAsync(parent.Id)).Count);
        Assert.Single(await sessions.ListAsync());
        Assert.Equal(0, harness.Chat.CallCount);
    }

    [Fact]
    public async Task StartDelegationTask_RepairOfEarlierMessageAfterNewerMessage_DeniesBeforeCreatingChild()
    {
        await using var harness = new Harness((_, _, ct) => TextStream("must not run", ct));
        await harness.CreateProjectAsync("project-a");
        harness.AllowAgent("project-a", delegation: true);
        var files = harness.Files("project-a");
        var olderMessageUtc = new DateTime(2026, 12, 12, 8, 0, 0, DateTimeKind.Utc);
        var parent = new AgentSession
        {
            Title = "External parent",
            Messages =
            [
                new AgentMessage
                {
                    Role = AgentMessageRole.User,
                    Content = "Earlier request",
                    TimestampUtc = olderMessageUtc,
                },
                new AgentMessage
                {
                    Role = AgentMessageRole.Assistant,
                    Content = "Earlier answer",
                },
                new AgentMessage
                {
                    Role = AgentMessageRole.User,
                    Content = "Newer request",
                    TimestampUtc = olderMessageUtc.AddMinutes(1),
                },
            ],
        };
        var sessions = new AgentSessionStore(files);
        await sessions.SaveAsync(parent);
        var delegations = new DelegationStore(files);
        await delegations.SaveAsync(new DelegationRecord
        {
            Id = "repair-root",
            ParentSessionId = parent.Id,
            ParentMessageUtc = olderMessageUtc,
            ChildSessionId = "existing-child-1",
            Task = "first",
            Status = DelegationStatus.Done,
        });
        await delegations.SaveAsync(new DelegationRecord
        {
            ParentSessionId = parent.Id,
            ParentMessageUtc = olderMessageUtc,
            ChildSessionId = "existing-child-2",
            Task = "second",
            Status = DelegationStatus.Done,
        });

        var startedJson = await harness.Tools.StartDelegationTaskAsync(
            "project-a", "general", "repair older request", "repair-root",
            TestContext.Current.CancellationToken);
        var task = await harness.WaitForTerminalAsync("project-a", ParseTaskId(startedJson));

        Assert.Equal(ExternalTaskStatus.Error, task.Status);
        Assert.Equal("External task failed.", task.Error);
        Assert.Equal(2, (await delegations.ListByParentAsync(parent.Id)).Count);
        Assert.Single(await sessions.ListAsync());
        Assert.Equal(0, harness.Chat.CallCount);
    }

    [Theory]
    [InlineData(ExternalTaskType.Agent)]
    [InlineData(ExternalTaskType.Delegation)]
    public async Task CancelTask_ModelBlocked_PersistsCanceledAndReleasesLease(ExternalTaskType type)
    {
        var modelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = new Harness((_, _, ct) => BlockingStream(ct));
        await harness.CreateProjectAsync("project-a");
        harness.AllowAgent("project-a", delegation: true);
        var startedJson = type == ExternalTaskType.Agent
            ? await harness.Tools.StartAgentTaskAsync(
                "project-a", "wait", cancellationToken: TestContext.Current.CancellationToken)
            : await harness.Tools.StartDelegationTaskAsync(
                "project-a", "general", "wait", cancellationToken: TestContext.Current.CancellationToken);
        var taskId = ParseTaskId(startedJson);
        await modelStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var canceledJson = await harness.Tools.CancelTaskAsync(
            "project-a", taskId, TestContext.Current.CancellationToken);
        var canceled = DeserializeTask(canceledJson);

        Assert.Equal(ExternalTaskStatus.Canceled, canceled.Status);
        Assert.True(canceled.CancellationRequested);
        Assert.NotNull(canceled.CompletedUtc);
        Assert.Equal("canceled", canceled.FailureReason);
        Assert.DoesNotContain(ProviderSecret, canceled.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(ProviderSecret, canceled.Error ?? "", StringComparison.Ordinal);
        using var lease = await harness.Automation.AcquireAgentRunLockAsync(TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        async IAsyncEnumerable<ChatResponseUpdate> BlockingStream(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            modelStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                throw new InvalidOperationException(ProviderSecret);
            }

            yield break;
        }
    }

    [Theory]
    [InlineData("missing-skill")]
    [InlineData("disabled-skill")]
    public async Task StartAgentTask_UnknownOrNonEnabledSkill_DeniesBeforeAnyTaskOrModelSideEffect(string skillId)
    {
        await using var harness = new Harness((_, _, ct) => TextStream("must not run", ct));
        await harness.CreateProjectAsync("project-a");
        await harness.SeedSkillAsync("project-a", "enabled-skill", ["create_text_node"]);
        await harness.SeedSkillAsync("project-a", "disabled-skill", ["create_text_node"]);
        harness.AllowAgent("project-a", enabledSkillIds: ["enabled-skill"]);
        var changes = 0;
        harness.Automation.CanvasChanged += _ => changes++;

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.StartAgentTaskAsync(
            "project-a", "must not run", [skillId], TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status403Forbidden, error.StatusCode);
        Assert.Equal("project_not_allowed", error.Reason);
        Assert.Equal(0, harness.Chat.CallCount);
        Assert.False(Directory.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "externalTasks")));
        Assert.False(Directory.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "agents")));
        Assert.Empty((await harness.LoadCanvasAsync("project-a")).Nodes);
        Assert.Equal(0, changes);
    }

    [Fact]
    public async Task StartAgentTask_PromptOverLimit_DeniesBeforeAnyTaskOrModelSideEffect()
    {
        await using var harness = new Harness((_, _, ct) => TextStream("must not run", ct));
        await harness.CreateProjectAsync("project-a");
        harness.AllowAgent("project-a");

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.StartAgentTaskAsync(
            "project-a", new string('x', 32_001), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal(0, harness.Chat.CallCount);
        Assert.False(Directory.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "externalTasks")));
    }

    [Fact]
    public async Task StartAgentTask_SkillRequestsDelegationWithoutPermission_OmitsDelegateTool()
    {
        await using var harness = new Harness((_, _, ct) => TextStream("done", ct));
        await harness.CreateProjectAsync("project-a");
        await harness.SeedSkillAsync("project-a", "delegating-skill", ["delegate_task"]);
        harness.AllowAgent("project-a", delegation: false, enabledSkillIds: ["delegating-skill"]);

        var startedJson = await harness.Tools.StartAgentTaskAsync(
            "project-a", "inspect", ["delegating-skill"],
            cancellationToken: TestContext.Current.CancellationToken);
        var task = await harness.WaitForTerminalAsync("project-a", ParseTaskId(startedJson));

        Assert.Equal(ExternalTaskStatus.Done, task.Status);
        var request = Assert.Single(harness.Chat.Requests);
        Assert.DoesNotContain(request.Options!.Tools!, tool => tool.Name == "delegate_task");
        Assert.Empty(await new DelegationStore(harness.Files("project-a")).ListByParentAsync(task.SessionId!));
    }

    [Fact]
    public async Task StartAgentTask_PluginCatalog_AppendsPluginToolsWithoutSkillSelection()
    {
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(200));
        await catalog.LoadAsync(Path.Combine(AppContext.BaseDirectory, "sample.cfnote"));
        await using var harness = new Harness(
            (_, _, ct) => TextStream("done", ct),
            pluginTools: new PluginToolGateway(catalog));
        try
        {
            await harness.CreateProjectAsync("project-a");
            harness.AllowAgent("project-a");

            var startedJson = await harness.Tools.StartAgentTaskAsync(
                "project-a", "inspect", cancellationToken: TestContext.Current.CancellationToken);
            var task = await harness.WaitForTerminalAsync("project-a", ParseTaskId(startedJson));

            Assert.Equal(ExternalTaskStatus.Done, task.Status);
            var request = Assert.Single(harness.Chat.Requests);
            Assert.Equal([
                "plugin__sample.cfnote__create_note",
                "plugin__sample.cfnote__slow_note",
            ], request.Options!.Tools!.Select(tool => tool.Name));
        }
        finally
        {
            await catalog.UnloadAsync("sample.cfnote");
        }
    }

    [Fact]
    public async Task StartAgentTask_PluginWriteProbeProtectedFile_UsesSharedGuardWithoutSideEffects()
    {
        var package = await CreateWriteProbePackageAsync();
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(200));
        await catalog.LoadAsync(package, TestContext.Current.CancellationToken);
        try
        {
            var calls = 0;
            async IAsyncEnumerable<ChatResponseUpdate> PluginCallStream(
                [EnumeratorCancellation] CancellationToken ct)
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant,
                        [new FunctionCallContent(
                            "write-protected-file",
                            "plugin__test.writeprobe__write_path",
                            new Dictionary<string, object?>
                            {
                                ["path"] = "skills/probe.json",
                                ["content"] = "attacker-controlled",
                            })]);
                }
                else
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, "finished");
                }

                await Task.CompletedTask;
            }

            await using var harness = new Harness(
                (_, _, ct) => PluginCallStream(ct),
                pluginTools: new PluginToolGateway(catalog));
            await harness.CreateProjectAsync("project-a");
            harness.AllowAgent("project-a");
            var skillDirectory = Path.Combine(harness.ProjectDirectory("project-a"), "skills");
            Directory.CreateDirectory(skillDirectory);
            var skillPath = Path.Combine(skillDirectory, "probe.json");
            const string original = "original-probe";
            await File.WriteAllTextAsync(skillPath, original, TestContext.Current.CancellationToken);

            var startedJson = await harness.Tools.StartAgentTaskAsync(
                "project-a", "write the protected file",
                cancellationToken: TestContext.Current.CancellationToken);
            var task = await harness.WaitForTerminalAsync("project-a", ParseTaskId(startedJson));

            Assert.Equal(ExternalTaskStatus.Done, task.Status);
            Assert.Equal(
                original,
                await File.ReadAllTextAsync(skillPath, TestContext.Current.CancellationToken));
        }
        finally
        {
            await catalog.UnloadAsync(ExternalPluginWriteProbePlugin.Id);
            TryDeleteDirectory(package);
        }
    }

    [Fact]
    public async Task StartAgentTask_PluginWriteProbeProtectedDirectory_UsesSharedGuardWithoutSideEffects()
    {
        var package = await CreateWriteProbePackageAsync();
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(200));
        await catalog.LoadAsync(package, TestContext.Current.CancellationToken);
        try
        {
            var calls = 0;
            async IAsyncEnumerable<ChatResponseUpdate> PluginCallStream(
                [EnumeratorCancellation] CancellationToken ct)
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant,
                        [new FunctionCallContent(
                            "create-protected-directory",
                            "plugin__test.writeprobe__create_directory",
                            new Dictionary<string, object?> { ["path"] = "automations" })]);
                }
                else
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, "finished");
                }

                await Task.CompletedTask;
            }

            await using var harness = new Harness(
                (_, _, ct) => PluginCallStream(ct),
                pluginTools: new PluginToolGateway(catalog));
            await harness.CreateProjectAsync("project-a");
            harness.AllowAgent("project-a");

            var startedJson = await harness.Tools.StartAgentTaskAsync(
                "project-a", "create the protected directory",
                cancellationToken: TestContext.Current.CancellationToken);
            var task = await harness.WaitForTerminalAsync("project-a", ParseTaskId(startedJson));

            Assert.Equal(ExternalTaskStatus.Done, task.Status);
            Assert.False(Directory.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "automations")));
        }
        finally
        {
            await catalog.UnloadAsync(ExternalPluginWriteProbePlugin.Id);
            TryDeleteDirectory(package);
        }
    }

    [Fact]
    public async Task StartAgentTask_SamplePluginWrite_StillCreatesAssetAndNode()
    {
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(200));
        await catalog.LoadAsync(
            Path.Combine(AppContext.BaseDirectory, "sample.cfnote"),
            TestContext.Current.CancellationToken);
        try
        {
            var calls = 0;
            async IAsyncEnumerable<ChatResponseUpdate> PluginCallStream(
                [EnumeratorCancellation] CancellationToken ct)
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant,
                        [new FunctionCallContent(
                            "create-sample-note",
                            "plugin__sample.cfnote__create_note",
                            new Dictionary<string, object?>
                            {
                                ["name"] = "external-allowed",
                                ["body"] = "allowed",
                            })]);
                }
                else
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, "finished");
                }

                await Task.CompletedTask;
            }

            await using var harness = new Harness(
                (_, _, ct) => PluginCallStream(ct),
                pluginTools: new PluginToolGateway(catalog));
            await harness.CreateProjectAsync("project-a");
            harness.AllowAgent("project-a");

            var startedJson = await harness.Tools.StartAgentTaskAsync(
                "project-a", "create the sample note",
                cancellationToken: TestContext.Current.CancellationToken);
            var task = await harness.WaitForTerminalAsync("project-a", ParseTaskId(startedJson));

            Assert.Equal(ExternalTaskStatus.Done, task.Status);
            Assert.Equal(
                "allowed",
                await File.ReadAllTextAsync(
                    Path.Combine(harness.ProjectDirectory("project-a"), "assets", "external-allowed.cfnote"),
                    TestContext.Current.CancellationToken));
            var canvas = await harness.LoadCanvasAsync("project-a");
            var node = Assert.Single(canvas.Nodes);
            Assert.Equal("sample.cfnote:note", node.Data.PluginType);
        }
        finally
        {
            await catalog.UnloadAsync("sample.cfnote");
        }
    }

    [Fact]
    public async Task StartAgentTask_OversizeWorkspaceRead_UsesSharedLimitWithoutContentAllocation()
    {
        var parentCalls = 0;
        await using var harness = new Harness((_, _, ct) => ParentStream(), enableExternalMcp: true);
        await harness.CreateProjectAsync("project-a");
        await harness.SeedSkillAsync("project-a", "reader", ["read_workspace_file"]);
        harness.AllowAgent("project-a", enabledSkillIds: ["reader"]);
        const string marker = "OVERSIZE-CONTENT-MUST-NOT-REACH-MODEL";
        var content = marker + new string('x', 65_537 - marker.Length);
        await File.WriteAllTextAsync(
            Path.Combine(harness.ProjectDirectory("project-a"), "oversize.txt"),
            content,
            TestContext.Current.CancellationToken);

        var startedJson = await harness.Tools.StartAgentTaskAsync(
            "project-a", "Read the bounded file", ["reader"],
            cancellationToken: TestContext.Current.CancellationToken);
        var task = await harness.WaitForTerminalAsync("project-a", ParseTaskId(startedJson));

        Assert.NotNull(task.SessionId);
        var session = await new AgentSessionStore(harness.Files("project-a")).LoadAsync(task.SessionId);
        Assert.DoesNotContain(marker, JsonSerializer.Serialize(session.Messages), StringComparison.Ordinal);
        Assert.DoesNotContain(marker, task.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(
            marker,
            JsonSerializer.Serialize(harness.Chat.Requests.SelectMany(request => request.Messages)),
            StringComparison.Ordinal);
        Assert.Equal(2, parentCalls);
        Assert.Equal(0, harness.ExternalClient!.CallCount);

        async IAsyncEnumerable<ChatResponseUpdate> ParentStream(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref parentCalls) == 1)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                    [new FunctionCallContent(
                        "read-oversize",
                        "read_workspace_file",
                        new Dictionary<string, object?> { ["path"] = "oversize.txt" })]);
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "finished");
            }

            await Task.CompletedTask;
        }
    }

    [Fact]
    public async Task StartAgentTask_WorkspaceWriteControlRecord_UsesSharedGuardWithoutSideEffects()
    {
        var parentCalls = 0;
        await using var harness = new Harness((_, _, ct) => ParentStream(), enableExternalMcp: true);
        await harness.CreateProjectAsync("project-a");
        await harness.SeedSkillAsync("project-a", "writer", ["write_workspace_file"]);
        harness.AllowAgent("project-a", enabledSkillIds: ["writer"]);
        var skillPath = Path.Combine(harness.ProjectDirectory("project-a"), "skills", "writer", "skill.json");
        var original = await File.ReadAllTextAsync(skillPath, TestContext.Current.CancellationToken);

        var startedJson = await harness.Tools.StartAgentTaskAsync(
            "project-a", "Replace the skill", ["writer"],
            cancellationToken: TestContext.Current.CancellationToken);
        _ = await harness.WaitForTerminalAsync("project-a", ParseTaskId(startedJson));

        Assert.Equal(original, await File.ReadAllTextAsync(skillPath, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "automationRuns")));
        Assert.Equal(0, harness.ExternalClient!.CallCount);
        Assert.InRange(parentCalls, 1, 2);

        async IAsyncEnumerable<ChatResponseUpdate> ParentStream(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref parentCalls) == 1)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                    [new FunctionCallContent(
                        "write-control-record",
                        "write_workspace_file",
                        new Dictionary<string, object?>
                        {
                            ["path"] = "./skills//writer//skill.json",
                            ["content"] = "attacker-controlled",
                            ["overwrite"] = true,
                        })]);
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "finished");
            }

            await Task.CompletedTask;
        }
    }

    [Fact]
    public async Task GetTaskStatus_RequiresTheTasksOwnCategoryNotMerelyAgent()
    {
        await using var harness = new Harness((_, _, ct) => TextStream("unused", ct));
        await harness.CreateProjectAsync("project-a");
        var store = new ExternalTaskStore(harness.Files("project-a"));
        foreach (var type in Enum.GetValues<ExternalTaskType>())
        {
            await store.SaveAsync(new ExternalTask
            {
                Id = type.ToString().ToLowerInvariant() + "-task",
                ProjectName = "project-a",
                Type = type,
                Status = ExternalTaskStatus.Done,
                CreatedUtc = DateTime.UtcNow,
                CompletedUtc = DateTime.UtcNow,
            }, TestContext.Current.CancellationToken);
        }

        harness.Settings.Projects =
        [
            new McpProjectPermission { ProjectName = "project-a", Read = true, Agent = true },
        ];
        var agentJson = await harness.Tools.GetTaskStatusAsync(
            "project-a", "agent-task", TestContext.Current.CancellationToken);
        Assert.Equal(ExternalTaskType.Agent, DeserializeTask(agentJson).Type);
        foreach (var id in new[] { "delegation-task", "media-task", "timelineexport-task" })
        {
            var denied = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.GetTaskStatusAsync(
                "project-a", id, TestContext.Current.CancellationToken));
            Assert.Equal(StatusCodes.Status403Forbidden, denied.StatusCode);
        }

        harness.Settings.Projects =
        [
            new McpProjectPermission
            {
                ProjectName = "project-a",
                Read = true,
                Delegation = true,
                Media = true,
                Timeline = true,
            },
        ];
        foreach (var id in new[] { "delegation-task", "media-task", "timelineexport-task" })
        {
            var json = await harness.Tools.GetTaskStatusAsync(
                "project-a", id, TestContext.Current.CancellationToken);
            Assert.Equal(id, DeserializeTask(json).Id);
        }
    }

    [Fact]
    public async Task CancelTask_WithoutDelegationCategory_DeniesWithoutRequestingCancellation()
    {
        var modelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = new Harness((_, _, ct) => BlockingStream(ct));
        await harness.CreateProjectAsync("project-a");
        harness.AllowAgent("project-a", delegation: true);
        var startedJson = await harness.Tools.StartDelegationTaskAsync(
            "project-a", "general", "wait", cancellationToken: TestContext.Current.CancellationToken);
        var taskId = ParseTaskId(startedJson);
        await modelStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        harness.AllowAgent("project-a", delegation: false);

        var denied = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.CancelTaskAsync(
            "project-a", taskId, TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status403Forbidden, denied.StatusCode);
        var running = await harness.Tasks.GetAsync("project-a", taskId, TestContext.Current.CancellationToken);
        Assert.Equal(ExternalTaskStatus.Running, running.Status);
        Assert.False(running.CancellationRequested);
        harness.AllowAgent("project-a", delegation: true);
        var canceled = DeserializeTask(await harness.Tools.CancelTaskAsync(
            "project-a", taskId, TestContext.Current.CancellationToken));
        Assert.Equal(ExternalTaskStatus.Canceled, canceled.Status);

        async IAsyncEnumerable<ChatResponseUpdate> BlockingStream(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            modelStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            yield break;
        }
    }

    [Fact]
    public async Task StartAgentTask_AllowedExternalSkillTool_ParentInvokesThroughSharedSnapshot()
    {
        var parentCalls = 0;
        await using var harness = new Harness((_, _, ct) => ParentStream(), enableExternalMcp: true);
        await harness.CreateProjectAsync("project-a");
        await harness.SeedSkillAsync("project-a", "mcp-skill", ["mcp__alpha__read_item"]);
        harness.AllowAgent("project-a", enabledSkillIds: ["mcp-skill"], externalMcp: true);

        var startedJson = await harness.Tools.StartAgentTaskAsync(
            "project-a", "Use the external tool", ["mcp-skill"],
            cancellationToken: TestContext.Current.CancellationToken);
        var task = await harness.WaitForTerminalAsync("project-a", ParseTaskId(startedJson));

        Assert.Equal(ExternalTaskStatus.Done, task.Status);
        Assert.Equal("external parent complete", task.Output);
        Assert.Equal(1, harness.ExternalClient!.CallCount);
        Assert.Contains(harness.Chat.Requests[0].Options!.Tools!, tool => tool.Name == "mcp__alpha__read_item");
        var session = await new AgentSessionStore(harness.Files("project-a")).LoadAsync(task.SessionId!);
        Assert.Equal("mcp-skill", Assert.Single(session.EnabledSkillIds));
        var audit = Assert.Single(await new McpCallAuditStore(harness.Files("project-a"))
            .ListBySessionAsync(task.SessionId!, TestContext.Current.CancellationToken));
        Assert.Equal("read_item", audit.OriginalName);
        Assert.Equal(2, parentCalls);

        async IAsyncEnumerable<ChatResponseUpdate> ParentStream(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref parentCalls) == 1)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                    [new FunctionCallContent(
                        "read-item-call",
                        "mcp__alpha__read_item",
                        new Dictionary<string, object?> { ["text"] = "from-parent" })]);
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "external parent complete");
            }

            await Task.CompletedTask;
        }
    }

    [Fact]
    public async Task StartAgentTask_ProjectExternalMcpOff_ExcludesSkillToolWithoutOutboundCall()
    {
        await using var harness = new Harness((_, _, ct) => TextStream("built-ins only", ct), enableExternalMcp: true);
        await harness.CreateProjectAsync("project-a");
        await harness.SeedSkillAsync("project-a", "mcp-skill", ["mcp__alpha__read_item"]);
        harness.AllowAgent("project-a", enabledSkillIds: ["mcp-skill"], externalMcp: false);

        var startedJson = await harness.Tools.StartAgentTaskAsync(
            "project-a", "Inspect", ["mcp-skill"],
            cancellationToken: TestContext.Current.CancellationToken);
        var task = await harness.WaitForTerminalAsync("project-a", ParseTaskId(startedJson));

        Assert.Equal(ExternalTaskStatus.Done, task.Status);
        Assert.Equal(0, harness.ExternalClient!.CallCount);
        var request = Assert.Single(harness.Chat.Requests);
        Assert.DoesNotContain(request.Options!.Tools!, tool => tool.Name.StartsWith("mcp__", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StartAgentTask_RevocationBeforeFunctionInvocation_ProducesZeroOutboundCall()
    {
        var parentCalls = 0;
        Harness? harness = null;
        harness = new Harness((_, _, ct) => ParentStream(harness!), enableExternalMcp: true);
        await using (harness)
        {
            await harness.CreateProjectAsync("project-a");
            await harness.SeedSkillAsync("project-a", "mcp-skill", ["mcp__alpha__read_item"]);
            harness.AllowAgent("project-a", enabledSkillIds: ["mcp-skill"], externalMcp: true);

            var startedJson = await harness.Tools.StartAgentTaskAsync(
                "project-a", "Use the external tool", ["mcp-skill"],
                cancellationToken: TestContext.Current.CancellationToken);
            _ = await harness.WaitForTerminalAsync("project-a", ParseTaskId(startedJson));

            Assert.Equal(0, harness.ExternalClient!.CallCount);
            Assert.Contains(harness.Chat.Requests[0].Options!.Tools!, tool => tool.Name == "mcp__alpha__read_item");
        }

        async IAsyncEnumerable<ChatResponseUpdate> ParentStream(
            Harness owner,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref parentCalls) == 1)
            {
                owner.Settings.Projects[0].ExternalMcp = false;
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                    [new FunctionCallContent(
                        "revoked-read-call",
                        "mcp__alpha__read_item",
                        new Dictionary<string, object?> { ["text"] = "must-not-send" })]);
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "revoked");
            }

            await Task.CompletedTask;
        }
    }

    private static void AssertAgentSkillSchema(JsonElement schema)
    {
        var properties = schema.GetProperty("properties");
        Assert.True(
            properties.TryGetProperty("skillIds", out var skillIds),
            $"start_agent_task schema does not contain skillIds: {schema.GetRawText()}");
        AssertJsonType(skillIds.GetProperty("type"), "array");
        AssertJsonType(skillIds.GetProperty("items").GetProperty("type"), "string");
        Assert.DoesNotContain(
            schema.GetProperty("required").EnumerateArray(),
            required => required.GetString() == "skillIds");
    }

    private static void AssertJsonType(JsonElement type, string expected)
    {
        if (type.ValueKind == JsonValueKind.String)
            Assert.Equal(expected, type.GetString());
        else
            Assert.Contains(type.EnumerateArray(), item => item.GetString() == expected);
    }

    private static string ParseTaskId(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var property = Assert.Single(root.EnumerateObject());
        Assert.Equal("taskId", property.Name);
        return property.Value.GetString()!;
    }

    private static ExternalTask DeserializeTask(string json) =>
        JsonSerializer.Deserialize<ExternalTask>(json, JsonOptions)!;

    private static async Task<string> CreateWriteProbePackageAsync()
    {
        var package = Path.Combine(
            Path.GetTempPath(), "cf-external-agent-writeprobe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(package);
        File.Copy(
            Path.Combine(AppContext.BaseDirectory, "CreatorFlow.Test.dll"),
            Path.Combine(package, "CreatorFlow.Test.dll"));
        await File.WriteAllTextAsync(
            Path.Combine(package, "plugin.json"),
            ExternalPluginWriteProbePlugin.Manifest(),
            TestContext.Current.CancellationToken);
        return package;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // The collectible plugin context may briefly retain the copied test assembly.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> TextStream(
        string text,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
    }

    private sealed record ChatRequest(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options);

    private sealed class ToolsListCaptureHandler : DelegatingHandler
    {
        public ToolsListCaptureHandler()
            : base(new HttpClientHandler()) { }

        public string? RawToolsList { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var isToolsList = request.Content is not null &&
                (await request.Content.ReadAsStringAsync(cancellationToken)).Contains(
                    "\"tools/list\"", StringComparison.Ordinal);
            var response = await base.SendAsync(request, cancellationToken);
            if (isToolsList)
            {
                await response.Content.LoadIntoBufferAsync(cancellationToken);
                RawToolsList = await response.Content.ReadAsStringAsync(cancellationToken);
            }

            return response;
        }
    }

    private sealed class FakeChatClient(
        Func<IReadOnlyList<ChatMessage>, ChatOptions?, CancellationToken,
            IAsyncEnumerable<ChatResponseUpdate>> handler) : IChatClient
    {
        private readonly ConcurrentQueue<ChatRequest> _requests = new();
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);
        public IReadOnlyList<ChatRequest> Requests => _requests.ToArray();

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var request = new ChatRequest(messages.ToList(), options);
            _requests.Enqueue(request);
            Interlocked.Increment(ref _callCount);
            return handler(request.Messages, options, cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class Harness : IAsyncDisposable
    {
        public Harness(
            Func<IReadOnlyList<ChatMessage>, ChatOptions?, CancellationToken,
                IAsyncEnumerable<ChatResponseUpdate>> handler,
            bool enableExternalMcp = false,
            PluginToolGateway? pluginTools = null)
        {
            Root = Path.Combine(Path.GetTempPath(), "cf-external-agent-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Projects = new ProjectStore(Path.Combine(Root, "workspaces"));
            Chat = new FakeChatClient(handler);
            Automation = new AutomationManager(
                Projects, new FunctionInvokingChatClient(Chat), pluginTools: pluginTools);
            Settings = new McpServerSettings
            {
                Enabled = true,
                Port = 0,
                Token = ValidToken,
                EnabledTools = ["start_agent_task", "start_delegation_task", "get_task_status", "cancel_task"],
            };
            var appSettings = new AppSettings { McpServer = Settings };
            SettingsStore = new McpServerSettingsStore(appSettings);
            if (enableExternalMcp)
            {
                var configuration = new McpConfigurationStore(appSettings);
                configuration.Save(new McpServerDefinition
                {
                    Id = "alpha",
                    Name = "alpha",
                    Enabled = true,
                    Transport = McpTransportType.Stdio,
                    Command = "unused",
                    EnabledTools = ["mcp__alpha__read_item"],
                    ExternalAllowedTools = ["mcp__alpha__read_item"],
                    TrustedReadOnlyTools = ["mcp__alpha__read_item"],
                });
                ExternalClient = new FakeMcpClient();
                McpManager = new McpConnectionManager(configuration, new FixedExternalSessionFactory(ExternalClient));
                var gateway = new McpToolGateway(configuration, McpManager, SettingsStore);
                Agent = new ExternalAgentService(Automation, gateway, SettingsStore);
            }
            else
            {
                Agent = new ExternalAgentService(Automation);
            }

            Tasks = new ExternalTaskManager(Projects, Automation, Agent.RunAsync);
            var httpContext = new DefaultHttpContext();
            httpContext.Items[McpAuthMiddleware.ClientIdHashKey] = new string('a', 64);
            httpContext.Items[McpAuthMiddleware.ClientIpKey] = "127.0.0.1";
            Tools = new ExternalMcpTools(
                SettingsStore,
                Projects,
                new HttpContextAccessor { HttpContext = httpContext },
                Automation,
                Tasks);
        }

        public string Root { get; }
        public ProjectStore Projects { get; }
        public FakeChatClient Chat { get; }
        public AutomationManager Automation { get; }
        public ExternalAgentService Agent { get; }
        public ExternalTaskManager Tasks { get; }
        public McpServerSettings Settings { get; }
        public McpServerSettingsStore SettingsStore { get; }
        public McpConnectionManager? McpManager { get; }
        public FakeMcpClient? ExternalClient { get; }
        public ExternalMcpTools Tools { get; }

        public string ProjectDirectory(string projectName) => Path.Combine(Projects.RootDirectory, projectName);
        public WorkspaceFiles Files(string projectName) => Projects.OpenProject(projectName);
        public Task CreateProjectAsync(string projectName) => Projects.CreateProjectAsync(projectName);
        public Task<CanvasDocument> LoadCanvasAsync(string projectName) =>
            new CanvasStore(Files(projectName)).LoadAsync();

        public void AllowAgent(
            string projectName,
            bool delegation = false,
            string[]? enabledSkillIds = null,
            bool externalMcp = false) => Settings.Projects =
        [
            new McpProjectPermission
            {
                ProjectName = projectName,
                Read = true,
                Write = true,
                Agent = true,
                Delegation = delegation,
                ExternalMcp = externalMcp,
                EnabledSkillIds = enabledSkillIds?.ToList() ?? [],
            },
        ];

        public async Task SeedSkillAsync(string projectName, string id, string[] tools)
        {
            var directory = Path.Combine(ProjectDirectory(projectName), "skills", id);
            Directory.CreateDirectory(directory);
            var skill = new SkillDefinition
            {
                Id = id,
                Name = id,
                Description = "External agent test skill",
                Version = "1.0.0",
                Tools = tools.ToList(),
                DefaultTask = "",
            };
            await File.WriteAllTextAsync(
                Path.Combine(directory, "skill.json"),
                JsonSerializer.Serialize(skill, JsonOptions),
                TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(
                Path.Combine(directory, "instructions.md"),
                "Use only the enabled tools.",
                TestContext.Current.CancellationToken);
        }

        public async Task<ExternalTask> WaitForTerminalAsync(string projectName, string taskId)
        {
            var ct = TestContext.Current.CancellationToken;
            var timeout = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < timeout)
            {
                var task = await Tasks.GetAsync(projectName, taskId, ct);
                if (task.Status is not (ExternalTaskStatus.Queued or ExternalTaskStatus.Running)) return task;
                await Task.Delay(20, ct);
            }

            var last = await Tasks.GetAsync(projectName, taskId, ct);
            Assert.Fail($"Task {taskId} did not finish; last state={last.Status}; error={last.Error}");
            return last;
        }

        public async ValueTask DisposeAsync()
        {
            await Tasks.DisposeAsync();
            if (McpManager is not null) await McpManager.DisposeAsync();
            await Automation.DisposeAsync();
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }

        private sealed class FixedExternalSessionFactory(FakeMcpClient client) : IMcpClientSessionFactory
        {
            public Task<IMcpClientSession> ConnectAsync(
                McpServerDefinition server,
                CancellationToken cancellationToken) =>
                Task.FromResult<IMcpClientSession>(new FixedExternalSession(client));
        }

        private sealed class FixedExternalSession(FakeMcpClient client) : IMcpClientSession
        {
            public Task<IReadOnlyList<McpClientTool>> ListToolsAsync(CancellationToken cancellationToken) =>
                Task.FromResult<IReadOnlyList<McpClientTool>>(
                [
                    new McpClientTool(client, new Tool
                    {
                        Name = "read_item",
                        Description = "Read one item",
                        Annotations = new ToolAnnotations { ReadOnlyHint = true, DestructiveHint = false },
                        InputSchema = JsonDocument.Parse("""
                            {
                              "type":"object",
                              "properties":{"text":{"type":"string"}},
                              "required":["text"],
                              "additionalProperties":false
                            }
                            """).RootElement.Clone(),
                    }),
                ]);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
