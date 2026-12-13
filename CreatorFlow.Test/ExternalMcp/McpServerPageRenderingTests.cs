using System.Text;
using System.Text.Json;
using Bunit;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Skills;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using CreatorFlow.UI.Components.Layout;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace CreatorFlow.Test.ExternalMcp;

public sealed class McpServerPageRenderingTests
{
    private const string ValidToken = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string TlsPassword = "dummy-tls-password-7f39";
    private const string ProviderSecret = "dummy-provider-secret-29f4";

    [Fact]
    public async Task Page_Default_IsObservedOffWithNoProjectOrToolAccess()
    {
        await using var harness = new PageHarness();

        var page = harness.Render();

        Assert.Equal("OFF", page.Find("#mcp-observed-state").TextContent.Trim());
        Assert.Contains("Chưa có endpoint", page.Find("#mcp-observed-endpoint").TextContent, StringComparison.Ordinal);
        Assert.Contains("Chưa có project nào được cấp quyền", page.Markup, StringComparison.Ordinal);
        Assert.Empty(harness.SettingsStore.Get().Projects);
        Assert.Empty(harness.SettingsStore.Get().EnabledTools);
        Assert.All(page.FindAll("input[data-global-tool]"), input => Assert.False(IsChecked(input)));
    }

    [Fact]
    public async Task Page_GlobalToolGrant_SavesOnlyTheExplicitSelection()
    {
        await using var harness = new PageHarness();
        var page = harness.Render();

        page.Find("input[data-global-tool='get_canvas_summary']").Change(true);
        page.Find("#mcp-apply-settings").Click();

        page.WaitForAssertion(() => Assert.Contains(
            "get_canvas_summary", harness.SettingsStore.Get().EnabledTools));
        Assert.Equal("get_canvas_summary", Assert.Single(harness.SettingsStore.Get().EnabledTools));
        Assert.False(harness.SettingsStore.Get().Enabled);
    }

    [Fact]
    public async Task Page_EnableWithInvalidNetwork_ShowsValidationWithoutStartingOrSaving()
    {
        await using var harness = new PageHarness();
        var page = harness.Render();

        page.Find("#mcp-server-enabled").Change(true);
        page.Find("#mcp-server-bind").Change("0.0.0.0");
        page.Find("#mcp-apply-settings").Click();

        page.WaitForAssertion(() => Assert.Contains(
            "Loopback-only MCP binding requires exactly 127.0.0.1 or ::1",
            page.Find(".mcp-server-error").TextContent,
            StringComparison.Ordinal));
        Assert.False(harness.SettingsStore.Get().Enabled);
        Assert.Equal(McpServerHostState.Stopped, harness.Host.ObservedState);
        Assert.Null(harness.Host.ObservedEndpoint);
    }

    [Fact]
    public async Task Page_AddProjectCategoryAndSkill_SavesOnlyExplicitGrants()
    {
        await using var harness = new PageHarness();
        await harness.CreateProjectWithSkillAsync("demo", "review");
        var page = harness.Render();

        page.Find("#mcp-add-project-select").Change("demo");
        page.Find("#mcp-add-project").Click();
        page.WaitForAssertion(() => Assert.NotNull(page.Find("#mcp-project-0-read")));
        Assert.False(IsChecked(page.Find("#mcp-project-0-read")));
        Assert.False(IsChecked(page.Find("#mcp-project-0-write")));
        Assert.False(IsChecked(page.Find("#mcp-project-0-agent")));

        page.Find("#mcp-project-0-read").Change(true);
        page.Find("#mcp-project-0-write").Change(true);
        page.Find("#mcp-project-0-agent").Change(true);
        page.Find("#mcp-project-0-skill-0").Change(true);
        page.Find("#mcp-apply-settings").Click();

        page.WaitForAssertion(() =>
        {
            var permission = Assert.Single(harness.SettingsStore.Get().Projects);
            Assert.True(permission.Agent);
        });
        var saved = Assert.Single(harness.SettingsStore.Get().Projects);
        Assert.Equal("demo", saved.ProjectName);
        Assert.True(saved.Read);
        Assert.True(saved.Write);
        Assert.True(saved.Agent);
        Assert.False(saved.Delegation);
        Assert.False(saved.Media);
        Assert.False(saved.Timeline);
        Assert.False(saved.ExternalMcp);
        Assert.Equal("review", Assert.Single(saved.EnabledSkillIds));
        Assert.False(harness.SettingsStore.Get().Enabled);
    }

    [Fact]
    public async Task Page_CategoryPrerequisiteError_DoesNotSaveOrBroadenAccess()
    {
        await using var harness = new PageHarness();
        await harness.Projects.CreateProjectAsync("demo");
        var page = harness.Render();
        page.Find("#mcp-add-project-select").Change("demo");
        page.Find("#mcp-add-project").Click();
        page.WaitForAssertion(() => Assert.NotNull(page.Find("#mcp-project-0-write")));

        page.Find("#mcp-project-0-write").Change(true);
        page.Find("#mcp-apply-settings").Click();

        page.WaitForAssertion(() => Assert.Contains(
            "write permission requires read permission",
            page.Find(".mcp-server-error").TextContent,
            StringComparison.OrdinalIgnoreCase));
        Assert.Empty(harness.SettingsStore.Get().Projects);
    }

    [Fact]
    public async Task Page_Secrets_AreAbsentFromMaskedMarkupAndRevealOnlyOnDemand()
    {
        await using var harness = new PageHarness(ConfigurePrivateNetwork);
        var page = harness.Render();

        Assert.Equal("password", page.Find("#mcp-server-token").GetAttribute("type"));
        Assert.Equal("password", page.Find("#mcp-tls-password").GetAttribute("type"));
        Assert.DoesNotContain(ValidToken, page.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(TlsPassword, page.Markup, StringComparison.Ordinal);

        page.Find("#mcp-reveal-token").Click();
        Assert.Equal(ValidToken, page.Find("#mcp-server-token").GetAttribute("value"));
        Assert.DoesNotContain(TlsPassword, page.Markup, StringComparison.Ordinal);

        page.Find("#mcp-reveal-tls").Click();
        Assert.Equal(TlsPassword, page.Find("#mcp-tls-password").GetAttribute("value"));
    }

    [Fact]
    public async Task Page_ConfirmedRotate_ImmediatelyInvalidatesOldTokenAndMasksNewToken()
    {
        await using var harness = new PageHarness(ConfigurePrivateNetwork);
        var page = harness.Render();
        Assert.True(harness.SettingsStore.TokenMatches(ValidToken));

        page.Find("#mcp-rotate-token").Click();
        Assert.NotNull(page.Find("#mcp-confirm-rotate"));
        Assert.True(harness.SettingsStore.TokenMatches(ValidToken));
        page.Find("#mcp-confirm-rotate").Click();

        page.WaitForAssertion(() => Assert.False(harness.SettingsStore.TokenMatches(ValidToken)));
        var rotated = harness.SettingsStore.Get().Token;
        Assert.NotEqual(ValidToken, rotated);
        Assert.True(harness.SettingsStore.TokenMatches(rotated));
        Assert.Equal("password", page.Find("#mcp-server-token").GetAttribute("type"));
        Assert.DoesNotContain(rotated, page.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(ValidToken, page.Find(".mcp-server-notice").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Page_ExternalTools_BlockProcessAndRequireExplicitDestructiveGrants()
    {
        var tools = new[]
        {
            CreateTool("read_item", readOnly: true),
            CreateTool("delete_record", readOnly: false, destructive: true),
            CreateTool("run_shell", readOnly: true),
        };
        await using var harness = new PageHarness(tools: tools);
        harness.AddExternalServer();
        var page = harness.Render();

        page.WaitForAssertion(() => Assert.Equal(3, page.FindAll(".mcp-external-tool-row").Count), TimeSpan.FromSeconds(5));
        const string deleteId = "mcp__alpha__delete_record";
        const string processId = "mcp__alpha__run_shell";
        Assert.Contains("Bị chặn process execution", page.Find($"[data-tool-row='{processId}']").TextContent, StringComparison.Ordinal);
        Assert.True(page.Find(ToolSelector(processId, "client")).HasAttribute("disabled"));
        Assert.True(page.Find(ToolSelector(processId, "external")).HasAttribute("disabled"));
        Assert.True(page.Find(ToolSelector(processId, "destructive")).HasAttribute("disabled"));
        Assert.Contains("Destructive", page.Find($"[data-tool-row='{deleteId}'] .mcp-destructive-warning").TextContent, StringComparison.Ordinal);
        Assert.False(IsChecked(page.Find(ToolSelector(deleteId, "client"))));
        Assert.False(IsChecked(page.Find(ToolSelector(deleteId, "external"))));
        Assert.False(IsChecked(page.Find(ToolSelector(deleteId, "destructive"))));

        page.Find(ToolSelector(deleteId, "client")).Change(true);
        page.Find(ToolSelector(deleteId, "external")).Change(true);
        page.Find(ToolSelector(deleteId, "destructive")).Change(true);
        page.Find("#mcp-apply-settings").Click();

        page.WaitForAssertion(() => Assert.Contains(deleteId, harness.ConfigurationStore.GetRequired("alpha").DestructiveAllowedTools));
        var server = harness.ConfigurationStore.GetRequired("alpha");
        Assert.Contains(deleteId, server.EnabledTools);
        Assert.Contains(deleteId, server.ExternalAllowedTools);
        Assert.Contains(deleteId, server.DestructiveAllowedTools);
        Assert.DoesNotContain(processId, server.EnabledTools);
        Assert.DoesNotContain(processId, server.ExternalAllowedTools);
        Assert.DoesNotContain(processId, server.DestructiveAllowedTools);
    }

    [Fact]
    public async Task Page_UsesObservedHostStateAndDisposalDoesNotStopSharedHost()
    {
        await using var harness = new PageHarness((settings, _) =>
        {
            settings.Enabled = true;
            settings.Port = 0;
        });
        var configuredOnly = harness.Render();
        Assert.Equal("OFF", configuredOnly.Find("#mcp-observed-state").TextContent.Trim());
        Assert.DoesNotContain("LISTENING", configuredOnly.Markup, StringComparison.Ordinal);

        var endpoint = await harness.Host.StartAsync(Xunit.TestContext.Current.CancellationToken);
        Assert.NotNull(endpoint);
        var listening = harness.Render();
        Assert.Equal(McpServerHostState.Listening, harness.Host.ObservedState);
        Assert.Equal("LISTENING", listening.Find("#mcp-observed-state").TextContent.Trim());
        Assert.Contains(endpoint.Url, listening.Find("#mcp-observed-endpoint").TextContent, StringComparison.Ordinal);

        await harness.Context.DisposeComponentsAsync();
        Assert.Equal(McpServerHostState.Listening, harness.Host.ObservedState);
        Assert.NotNull(harness.Host.ObservedEndpoint);
    }

    [Fact]
    public async Task Page_StopListener_StopsSharedHostWithoutDisablingSavedConfiguration()
    {
        await using var harness = new PageHarness((settings, _) =>
        {
            settings.Enabled = true;
            settings.Port = 0;
        });
        await harness.Host.StartAsync(Xunit.TestContext.Current.CancellationToken);
        var page = harness.Render();

        page.Find("#mcp-stop-listener").Click();

        page.WaitForAssertion(() => Assert.Equal(McpServerHostState.Stopped, harness.Host.ObservedState));
        Assert.Null(harness.Host.ObservedEndpoint);
        Assert.True(harness.SettingsStore.Get().Enabled);
        Assert.Equal("OFF", page.Find("#mcp-observed-state").TextContent.Trim());
    }

    [Fact]
    public async Task Page_HealthCheck_UsesObservedEndpointAndReportsSuccess()
    {
        await using var harness = new PageHarness((settings, _) =>
        {
            settings.Enabled = true;
            settings.Port = 0;
        });
        await harness.Host.StartAsync(Xunit.TestContext.Current.CancellationToken);
        var page = harness.Render();

        page.Find("#mcp-health-test").Click();

        page.WaitForAssertion(() => Assert.Contains("Health OK", page.Find("#mcp-health-result").TextContent, StringComparison.Ordinal), TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(ValidToken, page.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(ProviderSecret, page.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Page_RecentCalls_AreNewestFirstRedactedAndCapped()
    {
        await using var harness = new PageHarness();
        await harness.Projects.CreateProjectAsync("alpha");
        await harness.Projects.CreateProjectAsync("zeta");
        var start = DateTime.UtcNow.AddMinutes(-30);
        for (var index = 0; index < 22; index++)
        {
            var project = index % 2 == 0 ? "alpha" : "zeta";
            var store = new ExternalCallAuditStore(harness.Projects.OpenProject(project));
            await store.SaveAsync(new ExternalCallAudit
            {
                Id = $"audit-{index:00}",
                ProjectName = project,
                Tool = $"tool_{index:00}",
                Status = ExternalCallAuditStatus.Done,
                StartedUtc = start.AddMinutes(index),
                CompletedUtc = start.AddMinutes(index).AddMilliseconds(20),
                DurationMs = 20,
                ArgumentsPreview = $"{{\"token\":\"{ValidToken}\"}}",
                ResultPreview = ProviderSecret,
                Error = $"provider {ProviderSecret}; bearer {ValidToken}",
            }, Xunit.TestContext.Current.CancellationToken);
        }

        var page = harness.Render();

        page.WaitForAssertion(() => Assert.Equal(20, page.FindAll(".mcp-external-audit-row").Count), TimeSpan.FromSeconds(5));
        Assert.Contains("tool_21", page.Markup, StringComparison.Ordinal);
        Assert.Contains("tool_02", page.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("tool_01", page.Markup, StringComparison.Ordinal);
        Assert.True(page.Markup.IndexOf("tool_21", StringComparison.Ordinal) < page.Markup.IndexOf("tool_20", StringComparison.Ordinal));
        Assert.DoesNotContain(ValidToken, page.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(ProviderSecret, page.Markup, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", page.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Navigation_ContainsMcpServerManagementRoute()
    {
        await using var harness = new PageHarness();

        var navigation = harness.Context.Render<NavMenu>();

        Assert.NotNull(navigation.Find("a[href='mcp-server']"));
    }

    private static bool IsChecked(AngleSharp.Dom.IElement element) =>
        ((AngleSharp.Html.Dom.IHtmlInputElement)element).IsChecked;

    private static string ToolSelector(string id, string policy) =>
        $"input[data-tool-id='{id}'][data-policy='{policy}']";

    private static McpClientTool CreateTool(string name, bool readOnly, bool destructive = false) =>
        new(new FakeMcpClient(), new Tool
        {
            Name = name,
            Description = $"Fixture {name}",
            Annotations = new ToolAnnotations
            {
                ReadOnlyHint = readOnly,
                DestructiveHint = destructive,
            },
            InputSchema = JsonDocument.Parse("""{"type":"object","additionalProperties":false}""").RootElement.Clone(),
        });

    private static void ConfigurePrivateNetwork(McpServerSettings settings, string root)
    {
        settings.AllowPrivateNetwork = true;
        settings.BindAddress = "127.0.0.1";
        settings.Port = 8443;
        settings.AllowedHosts = ["127.0.0.1"];
        settings.AllowedClientCidrs = ["127.0.0.0/8"];
        settings.TlsCertificatePath = Path.Combine(root, "certificates", "mcp.pfx");
        settings.TlsCertificatePassword = TlsPassword;
    }

    private sealed class PageHarness : IAsyncDisposable
    {
        private readonly string _root;
        private readonly AutomationManager _automation;

        public PageHarness(
            Action<McpServerSettings, string>? configureSettings = null,
            IReadOnlyList<McpClientTool>? tools = null)
        {
            _root = Path.Combine(Path.GetTempPath(), "cf-mcp-server-page-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            var serverSettings = new McpServerSettings { Token = ValidToken };
            configureSettings?.Invoke(serverSettings, _root);
            Settings = new AppSettings
            {
                McpServer = serverSettings,
                LlmApiKey = ProviderSecret,
            };
            Projects = new ProjectStore(Path.Combine(_root, "workspace"));
            SettingsStore = new McpServerSettingsStore(Settings);
            ConfigurationStore = new McpConfigurationStore(Settings);
            Connections = new McpConnectionManager(ConfigurationStore, new StubSessionFactory(tools ?? []));
            _automation = new AutomationManager(Projects, new ExternalMcpUnusedChatClient());
            Host = new McpServerHost(
                SettingsStore,
                Projects,
                _automation,
                new McpCertificateManager(),
                allowEphemeralPort: true,
                Settings,
                new McpToolGateway(ConfigurationStore, Connections, SettingsStore));
            Context = new Bunit.BunitContext();
            Context.Services.AddSingleton(Settings);
            Context.Services.AddSingleton(Projects);
            Context.Services.AddSingleton(SettingsStore);
            Context.Services.AddSingleton(ConfigurationStore);
            Context.Services.AddSingleton(Connections);
            Context.Services.AddSingleton(Host);
        }

        public AppSettings Settings { get; }
        public ProjectStore Projects { get; }
        public McpServerSettingsStore SettingsStore { get; }
        public McpConfigurationStore ConfigurationStore { get; }
        public McpConnectionManager Connections { get; }
        public McpServerHost Host { get; }
        public Bunit.BunitContext Context { get; }

        public IRenderedComponent<CreatorFlow.UI.Components.Pages.McpServer> Render() =>
            Context.Render<CreatorFlow.UI.Components.Pages.McpServer>();

        public void AddExternalServer() => ConfigurationStore.Save(new McpServerDefinition
        {
            Id = "alpha",
            Name = "Alpha",
            Enabled = true,
            Transport = McpTransportType.StreamableHttp,
            Url = "https://example.com/mcp",
            Headers = new Dictionary<string, string> { ["Authorization"] = ProviderSecret },
        });

        public async Task CreateProjectWithSkillAsync(string projectName, string skillId)
        {
            var ct = Xunit.TestContext.Current.CancellationToken;
            _ = await Projects.CreateProjectAsync(projectName);
            var files = Projects.OpenProject(projectName);
            await files.MkdirAsync("skills", ct);
            await files.MkdirAsync($"skills/{skillId}", ct);
            await files.WriteJsonAsync($"skills/{skillId}/skill.json", new SkillDefinition
            {
                Id = skillId,
                Name = "Review",
                Description = "Review the selected work.",
                Version = "1.0.0",
                Tools = ["get_canvas_summary"],
            }, false, ct);
            await files.WriteAsync($"skills/{skillId}/instructions.md", "Review carefully.", false, ct);
        }

        public async ValueTask DisposeAsync()
        {
            Context.Dispose();
            await Host.DisposeAsync();
            await Connections.DisposeAsync();
            await _automation.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class StubSessionFactory(IReadOnlyList<McpClientTool> tools) : IMcpClientSessionFactory
    {
        public Task<IMcpClientSession> ConnectAsync(McpServerDefinition server, CancellationToken cancellationToken) =>
            Task.FromResult<IMcpClientSession>(new StubSession(tools));
    }

    private sealed class StubSession(IReadOnlyList<McpClientTool> tools) : IMcpClientSession
    {
        public Task<IReadOnlyList<McpClientTool>> ListToolsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(tools);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
