using System.Runtime.CompilerServices;
using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Storyboard;
using CreatorFlow.Core.Workspace;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace CreatorFlow.Test;

public class AgentDelegationServiceTests
{
    private const int ReportLimit = 20_000;
    private const string ValidStoryboardJson = """
        {"title":"Phố cổ buổi sáng","shots":[{"title":"Mở đầu","description":"Nắng trên mái ngói","prompt":"Old town at sunrise","durationSeconds":5}]}
        """;
    private static readonly DateTime ParentMessageUtc = new(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task DelegateAsync_CreatesAuditedChildWithOnlyReadOnlyTools()
    {
        using var fixture = new Fixture();
        var client = Returning("delegated ", "report");
        var service = fixture.CreateService(client);

        var record = await service.DelegateAsync(
            fixture.Parent, "Inspect the project", DelegationPurpose.General, null,
            TestContext.Current.CancellationToken);

        Assert.Equal(DelegationStatus.Done, record.Status);
        Assert.Equal(fixture.Parent.Id, record.ParentSessionId);
        Assert.Equal(ParentMessageUtc, record.ParentMessageUtc);
        Assert.Equal("delegated report", record.Report);
        Assert.Equal(DelegationPurpose.General, record.Purpose);
        Assert.Equal("Inspect the project", record.Task);
        Assert.Null(record.RepairOf);
        Assert.Null(record.ErrorMessage);
        Assert.NotNull(record.StartedUtc);
        Assert.NotNull(record.CompletedUtc);
        Assert.Empty(record.ValidationErrors);

        var child = await fixture.Sessions.LoadAsync(record.ChildSessionId);
        Assert.Equal(fixture.Parent.Id, child.ParentSessionId);
        Assert.Equal(3, child.Messages.Count);
        Assert.Equal(AgentMessageRole.System, child.Messages[0].Role);
        Assert.False(string.IsNullOrWhiteSpace(child.Messages[0].Content));
        Assert.Equal(AgentMessageRole.User, child.Messages[1].Role);
        Assert.Equal("Inspect the project", child.Messages[1].Content);
        Assert.Equal(AgentMessageRole.Assistant, child.Messages[2].Role);
        Assert.Equal("delegated report", child.Messages[2].Content);

        var request = Assert.IsType<List<ChatMessage>>(client.LastRequest);
        Assert.Equal(2, request.Count);
        Assert.Equal(ChatRole.System, request[0].Role);
        Assert.Equal(ChatRole.User, request[1].Role);
        Assert.Equal("Inspect the project", request[1].Text);
        var toolNames = client.LastOptions!.Tools!.Select(tool => tool.Name).ToArray();
        Assert.Equal(["get_canvas_summary", "read_workspace_file", "recall"], toolNames);
        Assert.Empty(fixture.Document.Nodes);
        Assert.Empty(fixture.Document.Edges);

        var persisted = await fixture.Delegations.LoadAsync(record.Id);
        Assert.Equal(DelegationStatus.Done, persisted.Status);
        Assert.Equal("delegated report", persisted.Report);
    }

    [Fact]
    public async Task DelegateAsync_PluginCatalog_AppendsOnlyReadOnlyPluginTools()
    {
        using var fixture = new Fixture();
        var client = Returning("delegated ", "report");
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(200));
        await catalog.LoadAsync(Path.Combine(AppContext.BaseDirectory, "sample.cfnote"));
        var service = new AgentDelegationService(
            fixture.Files,
            fixture.Document,
            client,
            fixture.Sessions,
            fixture.Delegations,
            fixture.Storyboards,
            pluginTools: new PluginToolGateway(catalog));
        try
        {
            var record = await service.DelegateAsync(
                fixture.Parent, "Inspect the project", DelegationPurpose.General, null,
                TestContext.Current.CancellationToken);

            Assert.Equal(DelegationStatus.Done, record.Status);
            var toolNames = client.LastOptions!.Tools!.Select(tool => tool.Name).ToArray();
            Assert.Equal([
                "get_canvas_summary",
                "read_workspace_file",
                "recall",
                "plugin__sample.cfnote__slow_note",
            ], toolNames);
            Assert.DoesNotContain("plugin__sample.cfnote__create_note", toolNames);
        }
        finally
        {
            await catalog.UnloadAsync("sample.cfnote");
        }
    }

    [Fact]
    public async Task ParentRun_McpSnapshotAndDelegation_IsolatesChildTools()
    {
        const string exposedId = "mcp__local__echo";
        using var fixture = new Fixture();
        var store = new McpConfigurationStore(new AppSettings());
        store.Save(new McpServerDefinition
        {
            Id = "local",
            Name = "Local",
            Enabled = true,
            Transport = McpTransportType.Stdio,
            Command = "unused",
            EnabledTools = [exposedId],
        });
        await using var connections = new McpConnectionManager(
            store, new FixedSessionFactory(new FakeMcpClient()));
        var gateway = new McpToolGateway(store, connections);
        var ct = TestContext.Current.CancellationToken;
        var snapshot = await gateway.CreateInteractiveSnapshotAsync(fixture.Files, fixture.Parent.Id, ct);
        var childClient = Returning("child report");
        var service = fixture.CreateService(childClient);
        var delegateTools = new DelegateTools(service, fixture.Parent);
        var builtInTools = AgentTooling.CreateTools(
            new CanvasTools(new CanvasStore(fixture.Files), fixture.Document),
            new WorkspaceTools(fixture.Files),
            new MemoryTools(fixture.Files),
            delegateTools,
            ["delegate_task"]);
        var parentTools = AgentTooling.MergeTools(builtInTools, snapshot.Tools);
        var parentModelCalls = 0;
        var parentClient = new FakeChatClient((_, _, _) => ParentModelStream());
        var parentRuntime = new AgentRuntime(
            new FunctionInvokingChatClient(parentClient), fixture.Sessions);

        async IAsyncEnumerable<ChatResponseUpdate> ParentModelStream(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref parentModelCalls) == 1)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                    [new FunctionCallContent(
                        "delegate-call-1",
                        "delegate_task",
                        new Dictionary<string, object?>
                        {
                            ["task"] = "Inspect through parent",
                            ["purpose"] = "general",
                        })]);
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "parent complete");
            }
            await Task.CompletedTask;
        }

        var parentChunks = new List<string>();
        await foreach (var chunk in parentRuntime.SendAsync(
            fixture.Parent, "Run parent delegation", parentTools, ct))
        {
            parentChunks.Add(chunk);
        }

        Assert.Equal("parent complete", string.Concat(parentChunks));
        Assert.Equal(2, parentClient.CallCount);
        Assert.Equal(1, childClient.CallCount);
        var delegation = Assert.Single(await fixture.Delegations.ListByParentAsync(fixture.Parent.Id));
        Assert.Equal(DelegationStatus.Done, delegation.Status);
        Assert.Equal("Inspect through parent", delegation.Task);
        Assert.NotNull(parentClient.LastOptions);
        var parentToolNames = parentClient.LastOptions!.Tools!.Select(tool => tool.Name).ToArray();
        Assert.Contains(exposedId, parentToolNames);
        Assert.Contains("delegate_task", parentToolNames);
        Assert.NotNull(childClient.LastOptions);
        var childToolNames = childClient.LastOptions!.Tools!.Select(tool => tool.Name).ToArray();
        Assert.Equal(["get_canvas_summary", "read_workspace_file", "recall"], childToolNames);
        Assert.DoesNotContain(childToolNames, name => name.StartsWith("mcp__", StringComparison.Ordinal));
        Assert.DoesNotContain("delegate_task", childToolNames);
    }

    [Fact]
    public async Task DelegateAsync_ThirdDelegationForSameMessage_IsRejectedWithoutCreatingFiles()
    {
        using var fixture = new Fixture();
        await fixture.Sessions.SaveAsync(fixture.Parent);
        for (var index = 0; index < 2; index++)
        {
            await fixture.Delegations.SaveAsync(new DelegationRecord
            {
                ParentSessionId = fixture.Parent.Id,
                ParentMessageUtc = ParentMessageUtc,
                ChildSessionId = "existing-child-" + index,
                Task = "existing task",
                Status = DelegationStatus.Done,
            });
        }

        var client = Returning("must not run");
        var service = fixture.CreateService(client);
        var before = SnapshotFiles(fixture.Root);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await service.DelegateAsync(
                fixture.Parent, "Third task", DelegationPurpose.General, null,
                TestContext.Current.CancellationToken));

        Assert.Contains("2", exception.Message);
        Assert.Equal(before, SnapshotFiles(fixture.Root));
        Assert.Equal(0, client.CallCount);
    }

    [Fact]
    public async Task DelegateAsync_SameParent_RunsOnlyOneChildAtATime()
    {
        using var fixture = new Fixture();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var maximumActive = 0;
        var client = new FakeChatClient((_, _, ct) => Stream());

        async IAsyncEnumerable<ChatResponseUpdate> Stream(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var current = Interlocked.Increment(ref active);
            InterlockedExtensionsMax(ref maximumActive, current);
            firstStarted.TrySetResult();
            try
            {
                await release.Task.WaitAsync(ct);
                yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }

        var firstService = fixture.CreateService(client);
        var secondService = fixture.CreateService(client);
        var first = firstService.DelegateAsync(
            fixture.Parent, "First", DelegationPurpose.General, null,
            TestContext.Current.CancellationToken);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var second = secondService.DelegateAsync(
            fixture.Parent, "Second", DelegationPurpose.General, null,
            TestContext.Current.CancellationToken);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        var callsBeforeRelease = client.CallCount;
        var running = await fixture.Delegations.ListByParentAsync(fixture.Parent.Id);
        release.TrySetResult();
        var records = await Task.WhenAll(first, second)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(1, callsBeforeRelease);
        Assert.Equal(1, maximumActive);
        Assert.Equal(2, client.CallCount);
        Assert.All(records, record => Assert.Equal(DelegationStatus.Done, record.Status));
        Assert.Contains(running, record => record.Status == DelegationStatus.Running);
    }

    [Fact]
    public async Task DelegateAsync_Storyboard_ParsesAndPersistsDraftBeforeReturn()
    {
        using var fixture = new Fixture();
        var service = fixture.CreateService(Returning("```json\n", ValidStoryboardJson, "\n```"));

        var record = await service.DelegateAsync(
            fixture.Parent, "Create a storyboard", DelegationPurpose.Storyboard, null,
            TestContext.Current.CancellationToken);

        Assert.Equal(DelegationStatus.Done, record.Status);
        Assert.Empty(record.ValidationErrors);
        var draft = Assert.Single(await fixture.Storyboards.ListByParentAsync(fixture.Parent.Id));
        Assert.Equal(record.Id, draft.DelegationId);
        Assert.Equal(StoryboardStatus.Pending, draft.Status);
        Assert.Equal("Phố cổ buổi sáng", draft.Title);
        var shot = Assert.Single(draft.Shots);
        Assert.Equal("Mở đầu", shot.Title);
        Assert.Equal(5, shot.DurationSeconds);
        Assert.Equal(0, shot.ShotOrder);
        Assert.Empty(fixture.Document.Nodes);
        Assert.Empty(fixture.Document.Edges);
    }

    [Fact]
    public async Task DelegateAsync_InvalidStoryboard_ReturnsValidationErrorsAndInvalidDraft()
    {
        using var fixture = new Fixture();
        var service = fixture.CreateService(Returning("{\"title\":\"Broken\",\"shots\":[]}"));

        var record = await service.DelegateAsync(
            fixture.Parent, "Create a storyboard", DelegationPurpose.Storyboard, null,
            TestContext.Current.CancellationToken);

        Assert.Equal(DelegationStatus.Done, record.Status);
        Assert.Contains(record.ValidationErrors, error => error.Contains("between 1 and 12"));
        var draft = Assert.Single(await fixture.Storyboards.ListByParentAsync(fixture.Parent.Id));
        Assert.Equal(StoryboardStatus.Invalid, draft.Status);
        Assert.Equal(record.ValidationErrors, draft.ValidationErrors);
        var persisted = await fixture.Delegations.LoadAsync(record.Id);
        Assert.Equal(record.ValidationErrors, persisted.ValidationErrors);
        Assert.Empty(fixture.Document.Nodes);
    }

    [Fact]
    public async Task DelegateAsync_StoryboardRepair_StalesPreviousPendingDraft()
    {
        using var fixture = new Fixture();
        var responses = new Queue<string[]>(new[]
        {
            new[] { ValidStoryboardJson },
            new[] { ValidStoryboardJson.Replace("Phố cổ buổi sáng", "Phố cổ buổi chiều") },
        });
        var client = new FakeChatClient((_, _, ct) => Stream(responses.Dequeue(), ct));
        var service = fixture.CreateService(client);

        var first = await service.DelegateAsync(
            fixture.Parent, "Create a storyboard", DelegationPurpose.Storyboard, null,
            TestContext.Current.CancellationToken);
        var oldDraft = await fixture.Storyboards.GetLatestPendingAsync(fixture.Parent.Id);
        var second = await service.DelegateAsync(
            fixture.Parent, "Repair the storyboard", DelegationPurpose.Storyboard, first.Id,
            TestContext.Current.CancellationToken);

        Assert.Equal(first.Id, second.RepairOf);
        var stale = await fixture.Storyboards.LoadAsync(oldDraft!.Id);
        Assert.Equal(StoryboardStatus.Stale, stale.Status);
        Assert.NotNull(stale.StaleUtc);
        var pending = await fixture.Storyboards.GetLatestPendingAsync(fixture.Parent.Id);
        Assert.NotNull(pending);
        Assert.Equal(second.Id, pending.DelegationId);
        Assert.Equal("Phố cổ buổi chiều", pending.Title);
        Assert.Equal(pending.Id, stale.SupersededById);
        Assert.Single(
            await fixture.Storyboards.ListByParentAsync(fixture.Parent.Id),
            draft => draft.Status == StoryboardStatus.Pending);
    }

    [Fact]
    public async Task DelegateAsync_ReportOverLimit_IsTruncatedAndAuditedAsError()
    {
        using var fixture = new Fixture();
        var service = fixture.CreateService(Returning(new string('x', ReportLimit + 1)));

        var record = await service.DelegateAsync(
            fixture.Parent, "Long report", DelegationPurpose.General, null,
            TestContext.Current.CancellationToken);

        Assert.Equal(DelegationStatus.Error, record.Status);
        Assert.Equal(ReportLimit, record.Report.Length);
        Assert.Equal(new string('x', ReportLimit), record.Report);
        Assert.Contains("20,000", record.ErrorMessage);
        Assert.NotNull(record.CompletedUtc);
        var persisted = await fixture.Delegations.LoadAsync(record.Id);
        Assert.Equal(DelegationStatus.Error, persisted.Status);
        Assert.Equal(ReportLimit, persisted.Report.Length);
    }

    [Fact]
    public async Task DelegateAsync_ChildExceedingTimeout_ReturnsPersistedTimeout()
    {
        using var fixture = new Fixture();
        var client = new FakeChatClient((_, _, ct) => WaitForever(ct));
        var service = fixture.CreateService(client, TimeSpan.FromMilliseconds(25));

        var record = await service.DelegateAsync(
                fixture.Parent, "Wait forever", DelegationPurpose.General, null,
                TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(DelegationStatus.Timeout, record.Status);
        Assert.False(string.IsNullOrWhiteSpace(record.ErrorMessage));
        Assert.NotNull(record.StartedUtc);
        Assert.NotNull(record.CompletedUtc);
        var persisted = await fixture.Delegations.LoadAsync(record.Id);
        Assert.Equal(DelegationStatus.Timeout, persisted.Status);
    }

    [Fact]
    public async Task DelegateAsync_ChildFailure_ReturnsErrorWithPartialReport()
    {
        using var fixture = new Fixture();
        var service = fixture.CreateService(new FakeChatClient((_, _, ct) => FailAfterPartial(ct)));

        var record = await service.DelegateAsync(
            fixture.Parent, "Fail", DelegationPurpose.General, null,
            TestContext.Current.CancellationToken);

        Assert.Equal(DelegationStatus.Error, record.Status);
        Assert.Equal("partial", record.Report);
        Assert.Contains("model failed", record.ErrorMessage);
        Assert.NotNull(record.CompletedUtc);
        var child = await fixture.Sessions.LoadAsync(record.ChildSessionId);
        Assert.Equal("partial", child.Messages.Last().Content);
    }

    [Fact]
    public async Task DelegateAsync_ChildSessionCannotDelegateAgain()
    {
        using var fixture = new Fixture();
        fixture.Parent.ParentSessionId = "grandparent";
        await fixture.Sessions.SaveAsync(fixture.Parent);
        var before = SnapshotFiles(fixture.Root);
        var service = fixture.CreateService(Returning("must not run"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await service.DelegateAsync(
                fixture.Parent, "Nested task", DelegationPurpose.General, null,
                TestContext.Current.CancellationToken));

        Assert.Equal(before, SnapshotFiles(fixture.Root));
    }

    private sealed class FixedSessionFactory(FakeMcpClient client) : IMcpClientSessionFactory
    {
        public Task<IMcpClientSession> ConnectAsync(
            McpServerDefinition server,
            CancellationToken cancellationToken) =>
            Task.FromResult<IMcpClientSession>(new FixedSession(client));
    }

    private sealed class FixedSession(FakeMcpClient client) : IMcpClientSession
    {
        public Task<IReadOnlyList<McpClientTool>> ListToolsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<McpClientTool>>([McpPolicyToolTests.CreateTool(client)]);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static FakeChatClient Returning(params string[] chunks) =>
        new((_, _, ct) => Stream(chunks, ct));

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream(
        IEnumerable<string> chunks,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var chunk in chunks)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, chunk);
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> WaitForever(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        yield break;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> FailAfterPartial(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        yield return new ChatResponseUpdate(ChatRole.Assistant, "partial");
        await Task.Yield();
        throw new InvalidOperationException("model failed");
    }

    private static void InterlockedExtensionsMax(ref int target, int value)
    {
        int current;
        do
        {
            current = Volatile.Read(ref target);
            if (current >= value) return;
        }
        while (Interlocked.CompareExchange(ref target, value, current) != current);
    }

    private static string[] SnapshotFiles(string root) =>
        Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private sealed class FakeChatClient : IChatClient
    {
        private readonly Func<IReadOnlyList<ChatMessage>, ChatOptions?, CancellationToken,
            IAsyncEnumerable<ChatResponseUpdate>> _handler;
        private int _callCount;

        public FakeChatClient(Func<IReadOnlyList<ChatMessage>, ChatOptions?, CancellationToken,
            IAsyncEnumerable<ChatResponseUpdate>> handler) => _handler = handler;

        public int CallCount => Volatile.Read(ref _callCount);
        public IReadOnlyList<ChatMessage>? LastRequest { get; private set; }
        public ChatOptions? LastOptions { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            LastRequest = messages.ToList();
            LastOptions = options;
            Interlocked.Increment(ref _callCount);
            return _handler(LastRequest, options, cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "cf-delegation-service-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Files = new WorkspaceFiles(Root);
            Document = new CanvasDocument();
            Sessions = new AgentSessionStore(Files);
            Delegations = new DelegationStore(Files);
            Storyboards = new StoryboardStore(Files);
            Parent = new AgentSession
            {
                Title = "Parent",
                Messages =
                [
                    new AgentMessage
                    {
                        Role = AgentMessageRole.User,
                        Content = "Earlier request",
                        TimestampUtc = ParentMessageUtc.AddMinutes(-1),
                    },
                    new AgentMessage { Role = AgentMessageRole.Assistant, Content = "Earlier answer" },
                    new AgentMessage
                    {
                        Role = AgentMessageRole.User,
                        Content = "Latest request",
                        TimestampUtc = ParentMessageUtc,
                    },
                ],
            };
        }

        public string Root { get; }
        public WorkspaceFiles Files { get; }
        public CanvasDocument Document { get; }
        public AgentSessionStore Sessions { get; }
        public DelegationStore Delegations { get; }
        public StoryboardStore Storyboards { get; }
        public AgentSession Parent { get; }

        public AgentDelegationService CreateService(FakeChatClient client, TimeSpan? timeout = null) =>
            timeout is { } value
                ? new AgentDelegationService(Files, Document, client, Sessions, Delegations, Storyboards, value)
                : new AgentDelegationService(Files, Document, client, Sessions, Delegations, Storyboards);

        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }
}
