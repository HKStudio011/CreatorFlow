using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Workspace;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace CreatorFlow.Test;

public class McpToolGatewayTests
{
    [Fact]
    public async Task InteractiveSnapshot_ReturnsEnabledToolsInDeterministicOrder()
    {
        await using var harness = new GatewayHarness();
        harness.AddServer("zeta", "zulu");
        harness.AddServer("alpha", "beta", "alpha");
        harness.SetTools("alpha", "new_tool", "beta", "alpha");
        harness.AddServer("empty");
        var ct = TestContext.Current.CancellationToken;

        var snapshot = await harness.Gateway.CreateInteractiveSnapshotAsync(harness.Files, "session-1", ct);

        Assert.Equal(
            ["mcp__alpha__alpha", "mcp__alpha__beta", "mcp__zeta__zulu"],
            snapshot.Tools.Select(tool => tool.Name));
        Assert.Equal(["mcp__alpha__new_tool"], snapshot.ExcludedTools);
        Assert.Empty(snapshot.Warnings);
        Assert.Empty(snapshot.Failures);
        Assert.Equal(0, harness.Factory.ConnectCount("empty"));
    }

    [Fact]
    public async Task InteractiveSnapshot_ServerFailureWarnsAndKeepsOtherServersAvailable()
    {
        await using var harness = new GatewayHarness();
        harness.AddServer("bad", "echo");
        harness.AddServer("good", "echo");
        harness.Factory.Fail("bad", new InvalidOperationException("discovery unavailable"));
        var ct = TestContext.Current.CancellationToken;

        var snapshot = await harness.Gateway.CreateInteractiveSnapshotAsync(harness.Files, "session-1", ct);

        Assert.Equal("mcp__good__echo", Assert.Single(snapshot.Tools).Name);
        Assert.Equal(["mcp__bad__echo"], snapshot.ExcludedTools);
        Assert.Contains(snapshot.Warnings, warning =>
            warning.Contains("bad", StringComparison.Ordinal) &&
            warning.Contains("discovery unavailable", StringComparison.Ordinal));
        Assert.Empty(snapshot.Failures);
    }

    [Fact]
    public async Task AutomationSnapshot_UsesOnlyRequestedGlobalIntersection()
    {
        await using var harness = new GatewayHarness();
        harness.AddServer("alpha", "echo", "other");
        var ct = TestContext.Current.CancellationToken;

        var snapshot = await harness.Gateway.CreateAutomationSnapshotAsync(
            harness.Files,
            "session-1",
            "automation-1",
            ["read_workspace_file", "mcp__alpha__echo"],
            ct);

        Assert.Equal("mcp__alpha__echo", Assert.Single(snapshot.Tools).Name);
        Assert.Empty(snapshot.ExcludedTools);
        Assert.Empty(snapshot.Warnings);
        Assert.Empty(snapshot.Failures);
    }

    [Theory]
    [InlineData("server-off")]
    [InlineData("tool-off")]
    [InlineData("removed")]
    [InlineData("server-missing")]
    [InlineData("discovery-error")]
    public async Task AutomationSnapshot_AnyRequiredFailureRemovesEveryMcpTool(string failureMode)
    {
        await using var harness = new GatewayHarness();
        harness.AddServer("alpha", "echo");
        harness.AddServer("good", "echo");
        var requiredId = "mcp__alpha__echo";
        switch (failureMode)
        {
            case "server-off":
                harness.Store.SetEnabled("alpha", false);
                break;
            case "tool-off":
                harness.Store.SetToolEnabled("alpha", requiredId, false);
                break;
            case "removed":
                harness.SetTools("alpha");
                break;
            case "server-missing":
                requiredId = "mcp__missing__echo";
                break;
            case "discovery-error":
                harness.Factory.Fail("alpha", new InvalidOperationException("offline"));
                break;
        }

        var snapshot = await harness.Gateway.CreateAutomationSnapshotAsync(
            harness.Files,
            "session-1",
            "automation-1",
            [requiredId, "mcp__good__echo"],
            TestContext.Current.CancellationToken);

        Assert.Empty(snapshot.Tools);
        Assert.NotEmpty(snapshot.Failures);
        Assert.Contains(requiredId, snapshot.ExcludedTools);
    }

    [Theory]
    [InlineData("interactive-stale")]
    [InlineData("interactive-error")]
    [InlineData("automation-stale")]
    public async Task Snapshots_ExternalIdentitiesAndErrors_RedactEveryDisplayedAndPersistedRepresentation(
        string scenario)
    {
        const string dummySecret = "dummySecret123";
        const string originalName = "echo_dummySecret123_suffix";
        var exposedId = McpToolNaming.Create("alpha", originalName);
        await using var harness = new GatewayHarness();
        harness.AddServerWithSecret("alpha", dummySecret, originalName);
        if (scenario == "interactive-error") harness.SetTools("alpha", originalName, originalName);
        else harness.SetTools("alpha");
        var ct = TestContext.Current.CancellationToken;

        var snapshot = scenario.StartsWith("interactive", StringComparison.Ordinal)
            ? await harness.Gateway.CreateInteractiveSnapshotAsync(harness.Files, "session-1", ct)
            : await harness.Gateway.CreateAutomationSnapshotAsync(
                harness.Files, "session-1", "run-1", [exposedId], ct);

        var displayed = snapshot.Warnings.Concat(snapshot.ExcludedTools).Concat(snapshot.Failures).ToArray();
        Assert.NotEmpty(displayed);
        Assert.All(displayed, text =>
        {
            Assert.DoesNotContain(dummySecret, text, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", text, StringComparison.Ordinal);
        });
        Assert.Equal(exposedId, Assert.Single(harness.Store.GetRequired("alpha").EnabledTools));
    }

    [Fact]
    public async Task Snapshots_NewRemovedAndReappearingTools_PreserveExplicitPreferences()
    {
        await using var harness = new GatewayHarness();
        const string echoId = "mcp__alpha__echo";
        const string newId = "mcp__alpha__new_tool";
        harness.AddServer("alpha", "echo");
        var ct = TestContext.Current.CancellationToken;

        harness.SetTools("alpha", "echo", "new_tool");
        var withNewTool = await harness.Gateway.CreateInteractiveSnapshotAsync(harness.Files, "session-1", ct);
        Assert.Equal(echoId, Assert.Single(withNewTool.Tools).Name);
        Assert.Contains(newId, withNewTool.ExcludedTools);

        harness.SetTools("alpha", "new_tool");
        var removed = await harness.Gateway.CreateInteractiveSnapshotAsync(harness.Files, "session-1", ct);
        Assert.Empty(removed.Tools);
        Assert.Contains(echoId, removed.ExcludedTools);
        Assert.Contains(removed.Warnings, warning => warning.Contains(echoId, StringComparison.Ordinal));

        var automation = await harness.Gateway.CreateAutomationSnapshotAsync(
            harness.Files, "session-1", "automation-1", [echoId], ct);
        Assert.Empty(automation.Tools);
        Assert.NotEmpty(automation.Failures);

        harness.SetTools("alpha", "echo", "new_tool");
        var reappeared = await harness.Gateway.CreateInteractiveSnapshotAsync(harness.Files, "session-1", ct);
        Assert.Equal(echoId, Assert.Single(reappeared.Tools).Name);
        Assert.DoesNotContain(echoId, reappeared.ExcludedTools);
    }

    [Theory]
    [InlineData("server")]
    [InlineData("tool")]
    public async Task SnapshotCreatedBeforeDisable_DeniesInvocationWithoutCallingInner(string disableLevel)
    {
        await using var harness = new GatewayHarness();
        const string exposedId = "mcp__alpha__echo";
        harness.AddServer("alpha", "echo");
        var ct = TestContext.Current.CancellationToken;
        var snapshot = await harness.Gateway.CreateInteractiveSnapshotAsync(harness.Files, "session-1", ct);
        var tool = Assert.IsType<McpPolicyTool>(Assert.Single(snapshot.Tools));
        var client = harness.Client("alpha");

        if (disableLevel == "server") harness.Store.SetEnabled("alpha", false);
        else harness.Store.SetToolEnabled("alpha", exposedId, false);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await tool.InvokeAsync(new AIFunctionArguments(), ct));

        Assert.Equal(0, client.CallCount);
        var audits = await new McpCallAuditStore(harness.Files).ListAsync(ct);
        var audit = Assert.Single(audits);
        Assert.Equal(McpCallAuditStatus.Denied, audit.Status);
        Assert.Equal("PolicyDenied", audit.ErrorCategory);
        Assert.Equal(exposedId, audit.ExposedId);
    }

    private sealed class GatewayHarness : IAsyncDisposable
    {
        private readonly string _root;
        private readonly Dictionary<string, FakeMcpClient> _clients = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string[]> _toolNames = new(StringComparer.Ordinal);

        public GatewayHarness()
        {
            _root = Path.Combine(Path.GetTempPath(), "cf-mcp-gateway-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            Files = new WorkspaceFiles(_root);
            Store = new McpConfigurationStore(new AppSettings());
            Factory = new MutableSessionFactory(this);
            Manager = new McpConnectionManager(Store, Factory);
            Gateway = new McpToolGateway(Store, Manager);
        }

        public WorkspaceFiles Files { get; }
        public McpConfigurationStore Store { get; }
        public MutableSessionFactory Factory { get; }
        public McpConnectionManager Manager { get; }
        public McpToolGateway Gateway { get; }

        public void AddServer(string id, params string[] enabledOriginalNames) =>
            AddServerCore(id, configuredSecret: null, enabledOriginalNames);

        public void AddServerWithSecret(string id, string configuredSecret, params string[] enabledOriginalNames) =>
            AddServerCore(id, configuredSecret, enabledOriginalNames);

        private void AddServerCore(string id, string? configuredSecret, params string[] enabledOriginalNames)
        {
            var definition = new McpServerDefinition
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
            };
            Store.Save(definition);
            _clients[id] = new FakeMcpClient();
            SetTools(id, enabledOriginalNames);
        }

        public void SetTools(string id, params string[] originalNames) => _toolNames[id] = originalNames;

        public FakeMcpClient Client(string id) => _clients[id];

        public IReadOnlyList<McpClientTool> ListTools(string id) =>
            _toolNames[id].Select(name => McpPolicyToolTests.CreateTool(_clients[id], name)).ToArray();

        public async ValueTask DisposeAsync()
        {
            await Manager.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class MutableSessionFactory(GatewayHarness harness) : IMcpClientSessionFactory
    {
        private readonly Dictionary<string, Exception> _failures = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _connectCounts = new(StringComparer.Ordinal);

        public int ConnectCount(string serverId) => _connectCounts.GetValueOrDefault(serverId);

        public void Fail(string serverId, Exception error) => _failures[serverId] = error;

        public Task<IMcpClientSession> ConnectAsync(
            McpServerDefinition server,
            CancellationToken cancellationToken)
        {
            _connectCounts[server.Id] = ConnectCount(server.Id) + 1;
            if (_failures.TryGetValue(server.Id, out var error)) throw error;
            return Task.FromResult<IMcpClientSession>(new MutableSession(() => harness.ListTools(server.Id)));
        }
    }

    private sealed class MutableSession(Func<IReadOnlyList<McpClientTool>> tools) : IMcpClientSession
    {
        public Task<IReadOnlyList<McpClientTool>> ListToolsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(tools());

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
