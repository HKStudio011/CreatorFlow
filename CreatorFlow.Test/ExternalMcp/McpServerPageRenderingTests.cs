using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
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
        Assert.Contains("Chưa cấp quyền project nào", page.Markup, StringComparison.Ordinal);
        Assert.Contains("Bật MCP server", page.Find(".mcp-server-header").TextContent, StringComparison.Ordinal);
        Assert.NotNull(page.Find(".mcp-server-header #mcp-server-enabled"));
        Assert.Contains("Cho phép mạng nội bộ", page.Markup, StringComparison.Ordinal);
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
    public async Task Page_ConfirmedCertificateRotation_RebindsWithUsableFingerprintWithoutLeaks()
    {
        await using var harness = new PageHarness(ConfigureHttps);
        var endpoint = await harness.Host.StartAsync(Xunit.TestContext.Current.CancellationToken);
        Assert.NotNull(endpoint);
        Assert.NotNull(endpoint.CertificateFingerprint);
        var previousFingerprint = endpoint.CertificateFingerprint;
        var page = harness.Render();

        page.Find("#mcp-rotate-certificate").Click();
        Assert.NotNull(page.Find("#mcp-confirm-certificate-rotation"));
        Assert.Equal(previousFingerprint, harness.Host.ObservedEndpoint!.CertificateFingerprint);
        page.Find("#mcp-confirm-certificate-rotation").Click();

        page.WaitForAssertion(() => Assert.NotEqual(
            previousFingerprint,
            harness.Host.ObservedEndpoint!.CertificateFingerprint), TimeSpan.FromSeconds(10));
        Assert.Equal(McpServerHostState.Listening, harness.Host.ObservedState);
        Assert.DoesNotContain(TlsPassword, page.Find(".mcp-server-notice").TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain(ValidToken, page.Find(".mcp-server-notice").TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", page.Markup, StringComparison.Ordinal);
        Assert.Equal("password", page.Find("#mcp-tls-password").GetAttribute("type"));

        page.Find("#mcp-health-test").Click();
        page.WaitForAssertion(
            () => Assert.Contains("Health OK", page.Find("#mcp-health-result").TextContent, StringComparison.Ordinal),
            TimeSpan.FromSeconds(8));
        AssertNoHealthSecrets(page);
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
        const string readId = "mcp__alpha__read_item";
        const string deleteId = "mcp__alpha__delete_record";
        const string processId = "mcp__alpha__run_shell";
        Assert.Contains("Bị chặn process execution", page.Find($"[data-tool-row='{DomKey(processId)}']").TextContent, StringComparison.Ordinal);
        Assert.True(page.Find(ToolSelector(processId, "client")).HasAttribute("disabled"));
        Assert.True(page.Find(ToolSelector(processId, "external")).HasAttribute("disabled"));
        Assert.True(page.Find(ToolSelector(processId, "trusted-readonly")).HasAttribute("disabled"));
        Assert.True(page.Find(ToolSelector(processId, "destructive")).HasAttribute("disabled"));
        Assert.True(page.Find(ToolSelector(deleteId, "trusted-readonly")).HasAttribute("disabled"));
        Assert.False(IsChecked(page.Find(ToolSelector(readId, "trusted-readonly"))));
        Assert.Contains("Trusted ReadOnly", page.Markup, StringComparison.Ordinal);
        Assert.Contains("Destructive", page.Find($"[data-tool-row='{DomKey(deleteId)}'] .mcp-destructive-warning").TextContent, StringComparison.Ordinal);
        Assert.False(IsChecked(page.Find(ToolSelector(deleteId, "client"))));
        Assert.False(IsChecked(page.Find(ToolSelector(deleteId, "external"))));
        Assert.False(IsChecked(page.Find(ToolSelector(deleteId, "destructive"))));

        page.Find(ToolSelector(readId, "client")).Change(true);
        page.Find(ToolSelector(readId, "external")).Change(true);
        page.Find(ToolSelector(readId, "trusted-readonly")).Change(true);
        page.Find(ToolSelector(deleteId, "client")).Change(true);
        page.Find(ToolSelector(deleteId, "external")).Change(true);
        page.Find(ToolSelector(deleteId, "destructive")).Change(true);
        page.Find("#mcp-apply-settings").Click();

        page.WaitForAssertion(() => Assert.Contains(deleteId, harness.ConfigurationStore.GetRequired("alpha").DestructiveAllowedTools));
        var server = harness.ConfigurationStore.GetRequired("alpha");
        Assert.Contains(readId, server.TrustedReadOnlyTools);
        Assert.DoesNotContain(deleteId, server.TrustedReadOnlyTools);
        Assert.Contains(deleteId, server.EnabledTools);
        Assert.Contains(deleteId, server.ExternalAllowedTools);
        Assert.Contains(deleteId, server.DestructiveAllowedTools);
        Assert.DoesNotContain(processId, server.EnabledTools);
        Assert.DoesNotContain(processId, server.ExternalAllowedTools);
        Assert.DoesNotContain(processId, server.TrustedReadOnlyTools);
        Assert.DoesNotContain(processId, server.DestructiveAllowedTools);
    }

    [Fact]
    public async Task Page_ExternalToolSecret_DoesNotLeakIntoDomAndGrantsStillMapToRawId()
    {
        var originalName = $"read_{ProviderSecret}_item";
        var exposedId = McpToolNaming.Create("alpha", originalName);
        await using var harness = new PageHarness(tools: [CreateTool(originalName, readOnly: true)]);
        harness.AddExternalServer();
        var page = harness.Render();
        page.WaitForAssertion(() => Assert.Single(page.FindAll(".mcp-external-tool-row")), TimeSpan.FromSeconds(5));

        Assert.False(
            page.Markup.Contains(ProviderSecret, StringComparison.Ordinal),
            "A discovery-derived secret leaked into page markup.");

        page.Find(ToolSelector(exposedId, "client")).Change(true);
        page.Find(ToolSelector(exposedId, "external")).Change(true);
        page.Find("#mcp-apply-settings").Click();

        page.WaitForAssertion(() => Assert.Contains(
            exposedId, harness.ConfigurationStore.GetRequired("alpha").ExternalAllowedTools));
        var saved = harness.ConfigurationStore.GetRequired("alpha");
        Assert.Contains(exposedId, saved.EnabledTools);
        Assert.Contains(exposedId, saved.ExternalAllowedTools);
        Assert.False(
            page.Markup.Contains(ProviderSecret, StringComparison.Ordinal),
            "A discovery-derived secret leaked into page markup after Apply.");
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
        Assert.DoesNotContain("Đang lắng nghe", configuredOnly.Markup, StringComparison.Ordinal);

        var endpoint = await harness.Host.StartAsync(Xunit.TestContext.Current.CancellationToken);
        Assert.NotNull(endpoint);
        var listening = harness.Render();
        Assert.Equal(McpServerHostState.Listening, harness.Host.ObservedState);
        Assert.Equal("Đang lắng nghe", listening.Find("#mcp-observed-state").TextContent.Trim());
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
    public async Task Page_HttpsHealthCheck_WithMatchingObservedFingerprint_Succeeds()
    {
        await using var harness = new PageHarness(ConfigureHttps);
        var endpoint = await harness.Host.StartAsync(Xunit.TestContext.Current.CancellationToken);
        Assert.NotNull(endpoint);
        Assert.Equal("https", new Uri(endpoint.Url).Scheme);
        Assert.False(string.IsNullOrWhiteSpace(endpoint.CertificateFingerprint));
        var page = harness.Render();

        page.Find("#mcp-health-test").Click();

        page.WaitForAssertion(
            () => Assert.Contains("Health OK", page.Find("#mcp-health-result").TextContent, StringComparison.Ordinal),
            TimeSpan.FromSeconds(8));
        AssertNoHealthSecrets(page);
    }

    [Fact]
    public async Task Page_HttpsHealthCheck_WithMismatchedObservedFingerprint_Fails()
    {
        await using var harness = new PageHarness(ConfigureHttps);
        var endpoint = await harness.Host.StartAsync(Xunit.TestContext.Current.CancellationToken);
        Assert.NotNull(endpoint);
        harness.Host.SetObserved(
            McpServerHostState.Listening,
            endpoint with { CertificateFingerprint = new string('0', 64) });
        var page = harness.Render();

        page.Find("#mcp-health-test").Click();

        page.WaitForAssertion(
            () => Assert.Contains("Health lỗi", page.Find("#mcp-health-result").TextContent, StringComparison.Ordinal),
            TimeSpan.FromSeconds(8));
        Assert.DoesNotContain("Health OK", page.Find("#mcp-health-result").TextContent, StringComparison.Ordinal);
        AssertNoHealthSecrets(page);
    }

    [Fact]
    public async Task Page_HealthCheck_DoesNotFollowRedirect()
    {
        await using var harness = new PageHarness();
        await using var server = OneShotHttpServer.Redirect();
        harness.Host.SetObserved(
            McpServerHostState.Listening,
            new McpEndpoint(server.EndpointUrl, IsPrivateNetwork: false, CertificateFingerprint: null));
        var page = harness.Render();

        page.Find("#mcp-health-test").Click();

        page.WaitForAssertion(
            () => Assert.Contains("HTTP 302", page.Find("#mcp-health-result").TextContent, StringComparison.Ordinal),
            TimeSpan.FromSeconds(8));
        await server.RequestReceived.WaitAsync(TimeSpan.FromSeconds(1), Xunit.TestContext.Current.CancellationToken);
        Assert.DoesNotContain("Health OK", page.Find("#mcp-health-result").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Page_HealthCheck_TimesOutWhenObservedEndpointDoesNotRespond()
    {
        await using var harness = new PageHarness();
        await using var server = OneShotHttpServer.Stall();
        harness.Host.SetObserved(
            McpServerHostState.Listening,
            new McpEndpoint(server.EndpointUrl, IsPrivateNetwork: false, CertificateFingerprint: null));
        var page = harness.Render();

        page.Find("#mcp-health-test").Click();

        page.WaitForAssertion(
            () => Assert.Contains("Health lỗi", page.Find("#mcp-health-result").TextContent, StringComparison.Ordinal),
            TimeSpan.FromSeconds(10));
        await server.RequestReceived.WaitAsync(TimeSpan.FromSeconds(1), Xunit.TestContext.Current.CancellationToken);
        Assert.DoesNotContain("Health OK", page.Find("#mcp-health-result").TextContent, StringComparison.Ordinal);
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
                ClientIp = index == 21 ? "203.0.113.44" : "198.51.100.10",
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
        Assert.Contains("203.0.113.44", page.Markup, StringComparison.Ordinal);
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

    private static string DomKey(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string ToolSelector(string id, string policy) =>
        $"input[data-tool-key='{DomKey(id)}'][data-policy='{policy}']";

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

    private static void ConfigureHttps(McpServerSettings settings, string root)
    {
        ConfigurePrivateNetwork(settings, root);
        settings.Enabled = true;
        settings.Port = 0;
    }

    private static void AssertNoHealthSecrets(IRenderedComponent<CreatorFlow.UI.Components.Pages.McpServer> page)
    {
        Assert.False(page.Markup.Contains(ValidToken, StringComparison.Ordinal), "Health output contained the bearer token.");
        Assert.False(page.Markup.Contains(TlsPassword, StringComparison.Ordinal), "Health output contained the TLS password.");
        Assert.False(page.Markup.Contains(ProviderSecret, StringComparison.Ordinal), "Health output contained the provider secret.");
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
            Context.Services.AddSingleton<McpServerSettingsCoordinator>();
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

    private sealed class OneShotHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _shutdown = new();
        private readonly TaskCompletionSource _requestReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _serving;

        private OneShotHttpServer(bool redirect)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            EndpointUrl = $"http://127.0.0.1:{port}/mcp";
            _serving = ServeAsync(redirect, port);
        }

        public string EndpointUrl { get; }

        public Task RequestReceived => _requestReceived.Task;

        public static OneShotHttpServer Redirect() => new(redirect: true);

        public static OneShotHttpServer Stall() => new(redirect: false);

        private async Task ServeAsync(bool redirect, int port)
        {
            using var client = await _listener.AcceptTcpClientAsync(_shutdown.Token);
            await using var stream = client.GetStream();
            var buffer = new byte[4096];
            var read = await stream.ReadAsync(buffer, _shutdown.Token);
            if (read == 0) return;
            _requestReceived.TrySetResult();
            if (!redirect)
            {
                await Task.Delay(Timeout.Infinite, _shutdown.Token);
                return;
            }

            var response = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{port}/redirected\r\n" +
                "Content-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(response, _shutdown.Token);
        }

        public async ValueTask DisposeAsync()
        {
            _shutdown.Cancel();
            _listener.Stop();
            try
            {
                await _serving;
            }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
            {
            }
            _shutdown.Dispose();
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
