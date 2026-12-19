using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.Storyboard;
using CreatorFlow.Core.Workspace;
using Microsoft.Extensions.AI;

namespace CreatorFlow.Test;

public class AgentToolingTests
{
    [Theory]
    [InlineData("create_text_node", typeof(CanvasTools), "CreateTextNode")]
    [InlineData("update_text_node", typeof(CanvasTools), "UpdateTextNode")]
    [InlineData("get_canvas_summary", typeof(CanvasTools), "GetCanvasSummary")]
    [InlineData("read_workspace_file", typeof(WorkspaceTools), "ReadWorkspaceFile")]
    [InlineData("write_workspace_file", typeof(WorkspaceTools), "WriteWorkspaceFile")]
    [InlineData("remember", typeof(MemoryTools), "Remember")]
    [InlineData("recall", typeof(MemoryTools), "Recall")]
    [InlineData("delegate_task", typeof(DelegateTools), "DelegateTask")]
    public void CreateTools_MapsAllowedNameToRegisteredMethod(
        string toolName,
        Type expectedDeclaringType,
        string expectedMethodName)
    {
        using var fixture = new Fixture();

        var tool = Assert.Single(AgentTooling.CreateTools(
            fixture.CanvasTools,
            fixture.WorkspaceTools,
            fixture.MemoryTools,
            fixture.DelegateTools,
            [toolName]));
        var function = Assert.IsAssignableFrom<AIFunction>(tool);

        Assert.Equal(toolName, function.Name);
        Assert.Equal(expectedDeclaringType, function.UnderlyingMethod?.DeclaringType);
        Assert.Equal(expectedMethodName, function.UnderlyingMethod?.Name);
    }

    [Fact]
    public void CreateTools_RejectsUnknownAndDuplicateNames_AndUsesRegistryOrder()
    {
        using var fixture = new Fixture();

        var tools = AgentTooling.CreateTools(
            fixture.CanvasTools,
            fixture.WorkspaceTools,
            fixture.MemoryTools,
            fixture.DelegateTools,
            ["recall", "run_code", "create_text_node", "recall"]);

        Assert.Equal(["create_text_node", "recall"], tools.Select(tool => tool.Name));
    }

    [Fact]
    public void CreateTools_WithoutDelegateTools_ExcludesDelegateTask()
    {
        using var fixture = new Fixture();

        var tools = AgentTooling.CreateTools(
            fixture.CanvasTools,
            fixture.WorkspaceTools,
            fixture.MemoryTools,
            delegateTools: null,
            ["delegate_task", "recall"]);

        Assert.Equal("recall", Assert.Single(tools).Name);
    }

    [Fact]
    public void CreateTools_RegisteredToolNames_PreservesLegacySetAndOrder()
    {
        using var fixture = new Fixture();

        var tools = AgentTooling.CreateTools(
            fixture.CanvasTools,
            fixture.WorkspaceTools,
            fixture.MemoryTools,
            fixture.DelegateTools,
            AgentTooling.RegisteredToolNames);

        Assert.Equal([
            "create_text_node",
            "update_text_node",
            "get_canvas_summary",
            "read_workspace_file",
            "write_workspace_file",
            "remember",
            "recall",
            "delegate_task",
        ], tools.Select(tool => tool.Name));
    }

    [Fact]
    public void MergeTools_WithoutMcpTools_PreservesBuiltInOrderAndInstances()
    {
        var builtInTools = new[]
        {
            CreateTool("recall"),
            CreateTool("create_text_node"),
        };

        var merged = AgentTooling.MergeTools(builtInTools, []);

        Assert.Equal(builtInTools, merged);
    }

    [Fact]
    public void MergeTools_AppendsMcpToolsInOrdinalNameOrder()
    {
        var firstBuiltIn = CreateTool("create_text_node");
        var secondBuiltIn = CreateTool("recall");
        var lastMcpTool = CreateTool("mcp__zeta__echo");
        var firstMcpTool = CreateTool("mcp__alpha__echo");

        var merged = AgentTooling.MergeTools(
            [firstBuiltIn, secondBuiltIn],
            [lastMcpTool, firstMcpTool]);

        Assert.Equal(
            ["create_text_node", "recall", "mcp__alpha__echo", "mcp__zeta__echo"],
            merged.Select(tool => tool.Name));
        Assert.Same(firstBuiltIn, merged[0]);
        Assert.Same(secondBuiltIn, merged[1]);
        Assert.Same(firstMcpTool, merged[2]);
        Assert.Same(lastMcpTool, merged[3]);
    }

    [Fact]
    public void MergeTools_DuplicateName_ThrowsInsteadOfOverridingBuiltIn()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => AgentTooling.MergeTools(
            [CreateTool("recall")],
            [CreateTool("recall")]));

        Assert.Contains("recall", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MergeTools_PluginToolsRemainAfterBuiltInsAndDuplicateNamesFailClosed()
    {
        var builtIn = CreateTool("create_text_node");
        var plugin = CreateTool("plugin__sample.cfnote__slow_note");

        var merged = AgentTooling.MergeTools([builtIn, plugin], []);

        Assert.Same(builtIn, merged[0]);
        Assert.Same(plugin, merged[1]);
        Assert.Throws<InvalidOperationException>(() => AgentTooling.MergeTools(
            [plugin], [CreateTool("plugin__sample.cfnote__slow_note")]));
    }

    [Fact]
    public async Task WorkspaceTools_InteractiveRead_KeepsUnboundedDefault()
    {
        using var fixture = new Fixture();
        var content = new string('x', 65_537);
        await fixture.WorkspaceTools.WriteWorkspaceFile("large.txt", content);

        var result = await fixture.WorkspaceTools.ReadWorkspaceFile("large.txt");

        Assert.Equal(content, result);
    }

    [Fact]
    public async Task SkillSelector_SelectionIsSavedOnCurrentSession()
    {
        using var fixture = new Fixture();
        var session = await fixture.Sessions.CreateAsync("Skills");
        session.EnabledSkillIds = ["alpha", "zeta"];

        await fixture.Sessions.SaveAsync(session);
        var loaded = await fixture.Sessions.LoadAsync(session.Id);

        Assert.Equal(["alpha", "zeta"], loaded.EnabledSkillIds);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root;

        public Fixture()
        {
            root = Path.Combine(Path.GetTempPath(), "cf-agent-tooling-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var files = new WorkspaceFiles(root);
            var document = new CanvasDocument();
            CanvasTools = new CanvasTools(new CanvasStore(files), document);
            WorkspaceTools = new WorkspaceTools(files);
            MemoryTools = new MemoryTools(files);
            Sessions = new AgentSessionStore(files);
            var service = new AgentDelegationService(
                files,
                document,
                new FakeChatClient(),
                Sessions,
                new DelegationStore(files),
                new StoryboardStore(files));
            DelegateTools = new DelegateTools(service, new AgentSession());
        }

        public CanvasTools CanvasTools { get; }
        public WorkspaceTools WorkspaceTools { get; }
        public MemoryTools MemoryTools { get; }
        public DelegateTools DelegateTools { get; }
        public AgentSessionStore Sessions { get; }

        public void Dispose()
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static AITool CreateTool(string name) => AIFunctionFactory.Create(NoOp, name: name);

    private static void NoOp() { }

    private sealed class FakeChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
