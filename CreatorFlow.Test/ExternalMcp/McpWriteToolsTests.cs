using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;

namespace CreatorFlow.Test.ExternalMcp;

public sealed class McpWriteToolsTests
{
    private const string ValidToken = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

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
                EnabledTools = ["create_text_node", "update_text_node", "write_workspace_file"],
            };
            var settingsStore = new McpServerSettingsStore(new AppSettings { McpServer = Settings });
            Automation = new AutomationManager(Projects, new ExternalMcpUnusedChatClient());
            var httpContext = new DefaultHttpContext();
            httpContext.Items[McpAuthMiddleware.ClientIdHashKey] = "client-hash";
            httpContext.Items[McpAuthMiddleware.ClientIpKey] = "127.0.0.1";
            Tools = new ExternalMcpTools(
                settingsStore, Projects, new HttpContextAccessor { HttpContext = httpContext }, Automation);
        }

        public string Root { get; }
        public ProjectStore Projects { get; }
        public McpServerSettings Settings { get; }
        public AutomationManager Automation { get; }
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
