using System.Text.Json;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;

namespace CreatorFlow.Test.ExternalMcp;

public sealed class McpWriteToolsTests
{
    private const string ValidToken = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string ValidCanvasJson = """
        {"nodes":[{"id":"new-node","type":0,"x":4,"y":8,"data":{"textContent":"new-content"}}],"edges":[]}
        """;

    [Fact]
    public async Task CreateTextNodeAsync_SavesOnlyRequestedProjectAndRaisesCanvasChanged()
    {
        await using var harness = new ToolHarness();
        harness.CreateProject("project-a");
        harness.CreateProject("project-b");
        harness.AllowWrite("project-a", "project-b");
        var changes = new List<string>();
        harness.Automation.CanvasChanged += changes.Add;

        var id = await harness.Tools.CreateTextNodeAsync(
            "project-a", "alpha content", 12, 34, TestContext.Current.CancellationToken);

        var projectA = await harness.LoadCanvasAsync("project-a");
        var node = Assert.Single(projectA.Nodes);
        Assert.Equal(id, node.Id);
        Assert.Equal(CanvasNodeType.Text, node.Type);
        Assert.Equal("alpha content", node.Data.TextContent);
        Assert.Equal(12, node.X);
        Assert.Equal(34, node.Y);
        Assert.Empty((await harness.LoadCanvasAsync("project-b")).Nodes);
        Assert.Equal(new[] { "project-a" }, changes);
    }

    [Fact]
    public async Task UpdateTextNodeAsync_SavesOnlyRequestedProjectAndRaisesCanvasChanged()
    {
        await using var harness = new ToolHarness();
        await harness.SeedTextNodeAsync("project-a", "node-a", "before-a");
        await harness.SeedTextNodeAsync("project-b", "node-b", "before-b");
        harness.AllowWrite("project-a", "project-b");
        var changes = new List<string>();
        harness.Automation.CanvasChanged += changes.Add;

        var result = await harness.Tools.UpdateTextNodeAsync(
            "project-a", "node-a", "after-a", TestContext.Current.CancellationToken);

        Assert.Equal("ok", result);
        var projectA = await harness.LoadCanvasAsync("project-a");
        Assert.Equal("after-a", Assert.Single(projectA.Nodes).Data.TextContent);
        var projectB = await harness.LoadCanvasAsync("project-b");
        Assert.Equal("before-b", Assert.Single(projectB.Nodes).Data.TextContent);
        Assert.Equal(new[] { "project-a" }, changes);
    }

    [Fact]
    public async Task CreateTextNodeAsync_MixedCaseProjectName_NotifiesCanonicalProjectName()
    {
        await using var harness = new ToolHarness();
        harness.CreateProject("Project-A");
        harness.AllowWrite("Project-A");
        var changes = new List<string>();
        harness.Automation.CanvasChanged += name =>
        {
            if (string.Equals(name, "Project-A", StringComparison.Ordinal)) changes.Add(name);
        };

        await harness.Tools.CreateTextNodeAsync(
            "project-a", "canonical event", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("canonical event", Assert.Single((await harness.LoadCanvasAsync("Project-A")).Nodes).Data.TextContent);
        Assert.Equal(new[] { "Project-A" }, changes);
    }

    [Fact]
    public async Task UpdateTextNodeAsync_MixedCaseProjectName_NotifiesCanonicalProjectName()
    {
        await using var harness = new ToolHarness();
        await harness.SeedTextNodeAsync("Project-A", "node-a", "before");
        harness.AllowWrite("Project-A");
        var changes = new List<string>();
        harness.Automation.CanvasChanged += name =>
        {
            if (string.Equals(name, "Project-A", StringComparison.Ordinal)) changes.Add(name);
        };

        var result = await harness.Tools.UpdateTextNodeAsync(
            "pRoJeCt-A", "node-a", "after", TestContext.Current.CancellationToken);

        Assert.Equal("ok", result);
        Assert.Equal("after", Assert.Single((await harness.LoadCanvasAsync("Project-A")).Nodes).Data.TextContent);
        Assert.Equal(new[] { "Project-A" }, changes);
    }

    [Theory]
    [InlineData("canvas.json", true)]
    [InlineData("./canvas.json", true)]
    [InlineData(".//canvas.json", true)]
    [InlineData(@".\canvas.json", true)]
    [InlineData("CANVAS.JSON", true)]
    [InlineData("canvas.json", false)]
    public async Task WriteWorkspaceFileAsync_CanvasJsonInvalidContent_DoesNotPublishOrNotify(
        string path, bool overwrite)
    {
        if (!OperatingSystem.IsWindows() &&
            (path.Contains('\\') || string.Equals(path, "CANVAS.JSON", StringComparison.Ordinal))) return;
        await using var harness = new ToolHarness();
        if (overwrite)
            await harness.SeedTextNodeAsync("project-a", "node-a", "original");
        else
            harness.CreateProject("project-a");
        harness.AllowWrite("project-a");
        var changes = new List<string>();
        harness.Automation.CanvasChanged += changes.Add;

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.WriteWorkspaceFileAsync(
            "project-a", path, "{ definitely not valid JSON", overwrite,
            TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal("validation_error", error.Error);
        if (overwrite)
            Assert.Equal("original", Assert.Single((await harness.LoadCanvasAsync("project-a")).Nodes).Data.TextContent);
        else
            Assert.False(File.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "canvas.json")));
        Assert.Empty(changes);
    }

    [Fact]
    public async Task WriteWorkspaceFileAsync_CanvasJsonWrongNodeValueType_DoesNotPublishOrNotify()
    {
        await using var harness = new ToolHarness();
        await harness.SeedTextNodeAsync("project-a", "node-a", "original");
        harness.AllowWrite("project-a");
        var changes = new List<string>();
        harness.Automation.CanvasChanged += changes.Add;
        const string content = """
            {"nodes":[{"id":"new-node","type":0,"x":"4","y":8,"data":{"textContent":"bad-number"}}],"edges":[]}
            """;

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.WriteWorkspaceFileAsync(
            "project-a", "canvas.json", content, overwrite: true,
            TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal("original", Assert.Single((await harness.LoadCanvasAsync("project-a")).Nodes).Data.TextContent);
        Assert.Empty(changes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteWorkspaceFileAsync_CanvasJsonValidContent_PublishesAndNotifiesCanonicalProject(
        bool overwrite)
    {
        await using var harness = new ToolHarness();
        if (overwrite)
            await harness.SeedTextNodeAsync("Project-A", "old-node", "old-content");
        else
            harness.CreateProject("Project-A");
        harness.AllowWrite("Project-A");
        var changes = new List<string>();
        harness.Automation.CanvasChanged += changes.Add;

        var result = await harness.Tools.WriteWorkspaceFileAsync(
            "project-a", overwrite ? "./canvas.json" : "canvas.json", ValidCanvasJson, overwrite,
            TestContext.Current.CancellationToken);

        Assert.Equal("ok", result);
        var canvasPath = Path.Combine(harness.ProjectDirectory("Project-A"), "canvas.json");
        Assert.True(File.Exists(canvasPath));
        var canvas = await harness.LoadCanvasAsync("Project-A");
        var node = Assert.Single(canvas.Nodes);
        Assert.Equal("new-node", node.Id);
        Assert.Equal("new-content", node.Data.TextContent);
        Assert.Equal(new[] { "Project-A" }, changes);
    }

    [Theory]
    [InlineData("automations/new.json", "automations/new.json", false)]
    [InlineData("./skills/new-skill/skill.json", "skills/new-skill/skill.json", false)]
    [InlineData(".//AUTOMATIONS//existing.json", "automations/existing.json", true)]
    [InlineData("skills/existing-skill/skill.json", "skills/existing-skill/skill.json", true)]
    [InlineData("agents/session.json", "agents/session.json", true)]
    [InlineData("delegations/delegation.json", "delegations/delegation.json", true)]
    [InlineData("storyboards/storyboard.json", "storyboards/storyboard.json", true)]
    [InlineData("externalTasks/task.json", "externalTasks/task.json", true)]
    [InlineData("mediaTasks/task.json", "mediaTasks/task.json", true)]
    [InlineData("mcpCalls/call.json", "mcpCalls/call.json", true)]
    [InlineData("mcpServerCalls/call.json", "mcpServerCalls/call.json", true)]
    [InlineData("timeline.json", "timeline.json", true)]
    [InlineData("assets/workflows/workflow.json", "assets/workflows/workflow.json", true)]
    [InlineData("assets/.staging/staged.json", "assets/.staging/staged.json", true)]
    public async Task WriteWorkspaceFileAsync_ControlRecordPaths_CannotCreateOverwriteOrRedirect(
        string path, string canonicalPath, bool existing)
    {
        await using var harness = new ToolHarness();
        harness.CreateProject("project-a");
        harness.AllowWrite("project-a");
        var target = Path.Combine(
            harness.ProjectDirectory("project-a"), canonicalPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (existing) await File.WriteAllTextAsync(target, "original", TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.WriteWorkspaceFileAsync(
            "project-a", path, "attacker-controlled", overwrite: true,
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal("validation_error", error.Error);
        if (existing)
            Assert.Equal("original", await File.ReadAllTextAsync(target, TestContext.Current.CancellationToken));
        else
            Assert.False(File.Exists(target));
        Assert.False(Directory.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "automationRuns")));
    }

    [Fact]
    public async Task WriteWorkspaceFileAsync_IsExclusiveByDefaultAndPreservesExistingContent()
    {
        await using var harness = new ToolHarness();
        harness.CreateProject("project-a");
        harness.AllowWrite("project-a");
        var cancellationToken = TestContext.Current.CancellationToken;

        var result = await harness.Tools.WriteWorkspaceFileAsync(
            "project-a", "notes.txt", "first", cancellationToken: cancellationToken);
        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.WriteWorkspaceFileAsync(
            "project-a", "notes.txt", "second", cancellationToken: cancellationToken));

        Assert.Equal("ok", result);
        Assert.Equal(StatusCodes.Status409Conflict, error.StatusCode);
        Assert.Equal("conflict", error.Error);
        Assert.Equal("first", await File.ReadAllTextAsync(
            Path.Combine(harness.ProjectDirectory("project-a"), "notes.txt"), cancellationToken));
    }

    [Fact]
    public async Task WriteWorkspaceFileAsync_ExplicitOverwriteReplacesExistingContent()
    {
        await using var harness = new ToolHarness();
        harness.CreateProject("project-a");
        harness.AllowWrite("project-a");
        var cancellationToken = TestContext.Current.CancellationToken;
        await harness.Tools.WriteWorkspaceFileAsync(
            "project-a", "notes.txt", "first", cancellationToken: cancellationToken);

        var result = await harness.Tools.WriteWorkspaceFileAsync(
            "project-a", "notes.txt", "second", overwrite: true, cancellationToken);

        Assert.Equal("ok", result);
        Assert.Equal("second", await File.ReadAllTextAsync(
            Path.Combine(harness.ProjectDirectory("project-a"), "notes.txt"), cancellationToken));
    }

    [Fact]
    public async Task WriteWorkspaceFileAsync_PathEscapeCreatesNothingOutsideProject()
    {
        await using var harness = new ToolHarness();
        harness.CreateProject("project-a");
        harness.AllowWrite("project-a");
        var escapedPath = Path.Combine(harness.Projects.RootDirectory, "escaped.txt");

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.WriteWorkspaceFileAsync(
            "project-a", "../escaped.txt", "must not escape",
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal("validation_error", error.Error);
        Assert.False(File.Exists(escapedPath));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task WriteTools_RequireBothReadAndWritePermission(bool read, bool write)
    {
        await using var harness = new ToolHarness();
        harness.CreateProject("project-a");
        harness.Settings.Projects =
        [
            new McpProjectPermission { ProjectName = "project-a", Read = read, Write = write },
        ];
        var cancellationToken = TestContext.Current.CancellationToken;

        await AssertProjectDenied(() => harness.Tools.CreateTextNodeAsync(
            "project-a", "denied", cancellationToken: cancellationToken));
        await AssertProjectDenied(() => harness.Tools.UpdateTextNodeAsync(
            "project-a", "node-a", "denied", cancellationToken));
        await AssertProjectDenied(() => harness.Tools.WriteWorkspaceFileAsync(
            "project-a", "denied.txt", "denied", overwrite: true, cancellationToken));

        Assert.Empty((await harness.LoadCanvasAsync("project-a")).Nodes);
        Assert.False(File.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "denied.txt")));
    }

    [Theory]
    [InlineData("create_text_node")]
    [InlineData("update_text_node")]
    [InlineData("write_workspace_file")]
    public async Task WriteTools_WaitForSharedLeaseThenMutateOnlyRequestedProject(string tool)
    {
        await using var harness = new ToolHarness();
        await harness.SeedTextNodeAsync("project-a", "node-a", "before-a");
        await harness.SeedTextNodeAsync("project-b", "node-b", "before-b");
        harness.AllowWrite("project-a", "project-b");
        var changes = new List<string>();
        harness.Automation.CanvasChanged += changes.Add;
        var cancellationToken = TestContext.Current.CancellationToken;
        var lease = await harness.Automation.AcquireAgentRunLockAsync(cancellationToken);

        bool completedWhileLeased;
        int nodeCountWhileLeased;
        string? textWhileLeased;
        bool fileExistsWhileLeased;
        string[] changesWhileLeased;
        var pending = InvokeAsync(harness, tool, cancellationToken);
        try
        {
            await Task.Delay(100, cancellationToken);
            completedWhileLeased = pending.IsCompleted;
            var canvas = await harness.LoadCanvasAsync("project-a");
            nodeCountWhileLeased = canvas.Nodes.Count;
            textWhileLeased = Assert.Single(canvas.Nodes).Data.TextContent;
            fileExistsWhileLeased = File.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "leased.txt"));
            changesWhileLeased = [.. changes];
        }
        finally
        {
            lease.Dispose();
        }

        await pending.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        Assert.False(completedWhileLeased);
        Assert.Empty(changesWhileLeased);
        Assert.Equal(1, nodeCountWhileLeased);
        Assert.Equal("before-a", textWhileLeased);
        Assert.False(fileExistsWhileLeased);
        var projectA = await harness.LoadCanvasAsync("project-a");
        if (tool == "create_text_node")
        {
            Assert.Equal(2, projectA.Nodes.Count);
            Assert.Equal("before-a", Assert.Single(projectA.Nodes, node => node.Id == "node-a").Data.TextContent);
            Assert.Equal("after-a", Assert.Single(projectA.Nodes, node => node.Id != "node-a").Data.TextContent);
        }
        else if (tool == "update_text_node")
        {
            Assert.Equal("after-a", Assert.Single(projectA.Nodes).Data.TextContent);
        }
        else
        {
            Assert.Equal("before-a", Assert.Single(projectA.Nodes).Data.TextContent);
            Assert.Equal("file-content", await File.ReadAllTextAsync(
                Path.Combine(harness.ProjectDirectory("project-a"), "leased.txt"), cancellationToken));
        }

        Assert.Equal("before-b", Assert.Single((await harness.LoadCanvasAsync("project-b")).Nodes).Data.TextContent);
        var expectedChanges = tool == "write_workspace_file" ? Array.Empty<string>() : new[] { "project-a" };
        Assert.Equal(expectedChanges, changes);
    }

    [Fact]
    public async Task CallPluginTool_InvalidArguments_PersistsSanitizedErrorAudit()
    {
        await using var harness = new ToolHarness();
        harness.CreateProject("project-a");
        harness.AllowWrite("project-a");
        await harness.Catalog.LoadAsync(
            Path.Combine(AppContext.BaseDirectory, "sample.cfnote"),
            TestContext.Current.CancellationToken);
        const string exposedName = "plugin__sample.cfnote__create_note";
        var cancellationToken = TestContext.Current.CancellationToken;

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.CallPluginToolAsync(
            "project-a", exposedName, JsonDocument.Parse("{}").RootElement, cancellationToken));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal("plugin_tool_input_invalid", error.Reason);
        var audit = Assert.Single(await harness.CreateProjectAuditStore("project-a").ListAsync(cancellationToken));
        Assert.Equal("call_plugin_tool", audit.Tool);
        Assert.Equal(exposedName, audit.ExternalToolName);
        Assert.Equal(ExternalCallAuditStatus.Error, audit.Status);
        Assert.Contains("plugin_tool_input_invalid", audit.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("CreateNoteTool", audit.Error, StringComparison.Ordinal);
    }

    private static Task<string> InvokeAsync(ToolHarness harness, string tool, CancellationToken cancellationToken) =>
        tool switch
        {
            "create_text_node" => harness.Tools.CreateTextNodeAsync(
                "project-a", "after-a", cancellationToken: cancellationToken),
            "update_text_node" => harness.Tools.UpdateTextNodeAsync(
                "project-a", "node-a", "after-a", cancellationToken),
            "write_workspace_file" => harness.Tools.WriteWorkspaceFileAsync(
                "project-a", "leased.txt", "file-content", cancellationToken: cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(tool)),
        };

    private static async Task AssertProjectDenied(Func<Task<string>> action)
    {
        var error = await Assert.ThrowsAsync<McpToolError>(action);
        Assert.Equal(StatusCodes.Status403Forbidden, error.StatusCode);
        Assert.Equal("project_not_allowed", error.Reason);
    }

    private sealed class ToolHarness : IAsyncDisposable
    {
        public ToolHarness()
        {
            Root = Path.Combine(Path.GetTempPath(), "cf-external-write-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Projects = new ProjectStore(Path.Combine(Root, "workspaces"));
            Settings = new McpServerSettings
            {
                Enabled = true,
                Port = 0,
                Token = ValidToken,
                EnabledTools =
                [
                    "create_text_node", "update_text_node", "write_workspace_file",
                    "list_plugin_tools", "call_plugin_tool",
                ],
            };
            AppSettings = new AppSettings { McpServer = Settings };
            var settingsStore = new McpServerSettingsStore(AppSettings);
            Automation = new AutomationManager(Projects, new ExternalMcpUnusedChatClient());
            Catalog = new PluginCatalog(TimeSpan.FromMilliseconds(200));
            PluginGateway = new PluginToolGateway(
                Catalog, new McpRedactorFactory(new McpConfigurationStore(AppSettings)));
            PluginToolService = new ExternalPluginToolService(Catalog, PluginGateway, Automation);
            var httpContext = new DefaultHttpContext();
            httpContext.Items[McpAuthMiddleware.ClientIdHashKey] = "client-hash";
            httpContext.Items[McpAuthMiddleware.ClientIpKey] = "127.0.0.1";
            Tools = new ExternalMcpTools(
                settingsStore,
                Projects,
                new HttpContextAccessor { HttpContext = httpContext },
                Automation,
                pluginToolService: PluginToolService);
        }

        public string Root { get; }
        public ProjectStore Projects { get; }
        public McpServerSettings Settings { get; }
        public AppSettings AppSettings { get; }
        public AutomationManager Automation { get; }
        public PluginCatalog Catalog { get; }
        public PluginToolGateway PluginGateway { get; }
        public ExternalPluginToolService PluginToolService { get; }
        public ExternalMcpTools Tools { get; }

        public string ProjectDirectory(string name) => Path.Combine(Projects.RootDirectory, name);

        public void CreateProject(string name) => Directory.CreateDirectory(ProjectDirectory(name));

        public void AllowWrite(params string[] names) => Settings.Projects = names
            .Select(name => new McpProjectPermission { ProjectName = name, Read = true, Write = true })
            .ToList();

        public async Task SeedTextNodeAsync(string projectName, string id, string content)
        {
            CreateProject(projectName);
            var document = new CanvasDocument();
            document.Nodes.Add(new CanvasNode
            {
                Id = id,
                Type = CanvasNodeType.Text,
                Data = new CanvasNodeData { TextContent = content },
            });
            await new CanvasStore(new WorkspaceFiles(ProjectDirectory(projectName))).SaveAsync(document);
        }

        public Task<CanvasDocument> LoadCanvasAsync(string projectName) =>
            new CanvasStore(new WorkspaceFiles(ProjectDirectory(projectName))).LoadAsync();

        public ExternalCallAuditStore CreateProjectAuditStore(string projectName) => new(
            new WorkspaceFiles(ProjectDirectory(projectName)), [ValidToken]);

        public async ValueTask DisposeAsync()
        {
            await Automation.DisposeAsync();
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }

}

internal sealed class ExternalMcpUnusedChatClient : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
