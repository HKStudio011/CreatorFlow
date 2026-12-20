using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Blazor.Diagrams;
using Blazor.Diagrams.Components;
using Blazor.Diagrams.Components.Renderers;
using Bunit;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.FileHandlers;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using CreatorFlow.PluginSdk;
using CreatorFlow.Test.ExternalMcp;
using CreatorFlow.UI.Components.Canvas;
using CreatorFlow.UI.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TestContext = Xunit.TestContext;

namespace CreatorFlow.Test.Plugins;

public sealed class PluginSystemAcceptanceTests
{
    private const string PluginId = "sample.cfnote";
    private const string CreateNote = "plugin__sample.cfnote__create_note";
    private const string SlowNote = "plugin__sample.cfnote__slow_note";
    private const string ProjectName = "acceptance";
    private const string ValidToken = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private static readonly string SamplePackage = Path.Combine(AppContext.BaseDirectory, "sample.cfnote");

    [Fact]
    public async Task RealSampleLifecycle_EndToEnd_InstallPreviewAgentMcpUpdateUnloadReload()
    {
        var output = TestContext.Current.TestOutputHelper!;
        await using var fixture = await Fixture.CreateAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        fixture.Settings.McpServer = new McpServerSettings
        {
            Enabled = true,
            BindAddress = "127.0.0.1",
            Port = 0,
            Token = ValidToken,
            EnabledTools = ["list_plugin_tools", "call_plugin_tool"],
            Projects = [new McpProjectPermission { ProjectName = ProjectName, Read = true, Write = true }],
        };

        var inspection = await fixture.Store.InspectAsync(SamplePackage, cancellationToken);
        var installed = await fixture.Store.InstallOrUpdateAsync(SamplePackage, cancellationToken);
        Assert.Equal(PluginId, inspection.Manifest.Id);
        Assert.Equal("1.0.0", installed.Version);
        Assert.Equal(PluginStatus.Loaded, installed.Status);
        Assert.Single(fixture.Catalog.Current.Handlers);
        Assert.Single(fixture.Catalog.Current.NodeSchemas);
        Assert.Equal(2, fixture.Catalog.Current.Tools.Count);

        var project = await fixture.Projects.CreateProjectAsync(ProjectName);
        var files = fixture.Projects.OpenProject(ProjectName);
        var registry = new FileHandlerRegistry(fixture.Catalog);
        await files.MkdirAsync("assets", cancellationToken);
        await files.WriteAsync("assets/preview.cfnote", "preview through installed plugin", ct: cancellationToken);
        var preview = await registry.PreviewAsync(files, "assets/preview.cfnote", cancellationToken);
        Assert.Equal(FilePreviewKind.Text, preview.Kind);
        Assert.Equal("preview through installed plugin", preview.TextContent);

        var store = new CanvasStore(files);
        var document = await store.LoadAsync();
        var gateway = new PluginToolGateway(fixture.Catalog);
        var agentTool = Assert.IsAssignableFrom<AIFunction>(gateway.CreateTools(files, store, document)
            .Single(tool => tool.Name == CreateNote));
        var agentResult = Assert.IsType<string>(await agentTool.InvokeAsync(new AIFunctionArguments
        {
            ["name"] = "agent-direct",
            ["body"] = "Created through the real agent AIFunction path.",
        }, cancellationToken));
        using (var agentJson = JsonDocument.Parse(agentResult))
        {
            Assert.Equal("assets/agent-direct.cfnote", agentJson.RootElement.GetProperty("path").GetString());
        }

        var afterAgent = await store.LoadAsync();
        var agentNodes = afterAgent.Nodes.Where(node => node.Type == CanvasNodeType.Plugin).ToArray();
        var agentNode = Assert.Single(agentNodes);
        agentNode.X = 123;
        agentNode.Y = 234;
        agentNode.Data.PluginProperties["future"] = new JsonObject { ["keep"] = "unknown" };
        var textNode = store.AddNode(afterAgent, CanvasNodeType.Text, 400, 200);
        store.AddEdge(afterAgent, agentNode.Id, textNode.Id);
        Assert.Equal("sample.cfnote:note", agentNode.Data.PluginType);
        Assert.Equal(1, agentNode.Data.PluginSchemaVersion);
        Assert.Equal("Created through the real agent AIFunction path.", agentNode.Data.PluginProperties["body"]!.GetValue<string>());
        Assert.Equal("assets/agent-direct.cfnote", agentNode.Data.PluginProperties["asset_path"]!.GetValue<string>());
        Assert.True(await files.ReadTextAsync(agentNode.Data.PluginProperties["asset_path"]!.GetValue<string>(), ct: cancellationToken) ==
            "Created through the real agent AIFunction path.");
        await store.SaveAsync(afterAgent);

        await using (var host = new McpServerHost(
            new McpServerSettingsStore(fixture.Settings), fixture.Projects,
            new AutomationManager(fixture.Projects, new ExternalMcpUnusedChatClient()),
            new McpCertificateManager(), allowEphemeralPort: true, appSettings: fixture.Settings,
            pluginCatalog: fixture.Catalog, pluginToolGateway: gateway))
        {
            var endpoint = await host.StartAsync(cancellationToken);
            Assert.NotNull(endpoint);
            Assert.StartsWith("http://127.0.0.1:", endpoint.Url, StringComparison.Ordinal);
            Assert.Equal(McpServerHostState.Listening, host.ObservedState);

            using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ValidToken);
            await using var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(endpoint.Url),
                TransportMode = HttpTransportMode.StreamableHttp,
                ConnectionTimeout = TimeSpan.FromSeconds(10),
            }, httpClient, loggerFactory: null, ownsHttpClient: false);
            using var mcpTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await using var mcpClient = await McpClient.CreateAsync(transport, cancellationToken: mcpTimeout.Token);

            var listed = await mcpClient.CallToolAsync("list_plugin_tools",
                new Dictionary<string, object?> { ["projectName"] = ProjectName }, cancellationToken: mcpTimeout.Token);
            Assert.NotEqual(true, listed.IsError);
            Assert.Contains(CreateNote, Text(listed), StringComparison.Ordinal);

            var called = await mcpClient.CallToolAsync("call_plugin_tool",
                new Dictionary<string, object?>
                {
                    ["projectName"] = ProjectName,
                    ["toolName"] = CreateNote,
                    ["arguments"] = JsonSerializer.SerializeToElement(new
                    {
                        name = "external-mcp", body = "Created through authenticated loopback MCP.",
                    }),
                }, cancellationToken: mcpTimeout.Token);
            Assert.NotEqual(true, called.IsError);
            Assert.Contains("assets/external-mcp.cfnote", Text(called), StringComparison.Ordinal);
            Assert.Equal(McpServerHostState.Listening, host.ObservedState);

            var afterMcp = await store.LoadAsync();
            Assert.Equal(2, afterMcp.Nodes.Count(node => node.Type == CanvasNodeType.Plugin));
            Assert.Contains(afterMcp.Nodes, node => node.Data.PluginType == "sample.cfnote:note" &&
                node.Data.PluginProperties["asset_path"]!.GetValue<string>() == "assets/external-mcp.cfnote");
            Assert.True(await files.ReadTextAsync("assets/external-mcp.cfnote", ct: cancellationToken) ==
                "Created through authenticated loopback MCP.");
            await store.SaveAsync(afterMcp);

            using var ui = new BunitContext { JSInterop = { Mode = JSRuntimeMode.Loose } };
            ui.Services.AddSingleton(fixture.Projects);
            ui.Services.AddSingleton(fixture.Catalog);
            ui.Services.AddSingleton(new FileHandlerRegistry(fixture.Catalog));
            ui.ComponentFactories.AddStub<AgentChat>();
            ui.ComponentFactories.Add<DiagramCanvas, DiagramCanvasStub>();
            var page = ui.Render<Canvas>(parameters => parameters.Add(p => p.ProjectName, ProjectName));
            page.WaitForAssertion(() =>
            {
                Assert.False(page.Find(".cf-btn-primary").HasAttribute("disabled"));
                Assert.Equal(2, page.FindAll("[data-field-id='body']").Count);
            });
            page.FindAll("[data-field-id='body']")[0].Input("Edited through the built-in schema renderer.");
            page.WaitForAssertion(() => Assert.Equal("Edited through the built-in schema renderer.",
                page.Find("[data-field-id='body']").GetAttribute("value")));
            page.Find(".cf-btn-primary").Click();
            page.WaitForAssertion(() => Assert.Contains("Đã lưu lúc", page.Markup, StringComparison.Ordinal));

            var updatedSource = fixture.CopySamplePackage();
            try
            {
                await EditManifestAsync(updatedSource, manifest =>
                {
                    manifest["version"] = "1.0.1";
                    var tools = manifest["tools"]!.AsArray();
                    tools.Single(tool => tool!["id"]!.GetValue<string>() == "create_note")!["description"] =
                        "Create a note asset and plugin node (updated).";
                });
                var updated = await fixture.Store.InstallOrUpdateAsync(updatedSource, cancellationToken);
                Assert.Equal("1.0.1", updated.Version);
                Assert.Equal(PluginStatus.Loaded, updated.Status);
                Assert.Equal("Create a note asset and plugin node (updated).",
                    fixture.Catalog.Current.Tools.Single(tool => tool.Name == CreateNote).Description);
                Assert.Equal(PluginStatus.Loaded, fixture.Catalog.Current.Plugins[PluginId].Status);
                var refreshed = await mcpClient.CallToolAsync("list_plugin_tools",
                    new Dictionary<string, object?> { ["projectName"] = ProjectName }, cancellationToken: mcpTimeout.Token);
                Assert.NotEqual(true, refreshed.IsError);
                Assert.Contains("Create a note asset and plugin node (updated).", Text(refreshed), StringComparison.Ordinal);
                Assert.Equal(McpServerHostState.Listening, host.ObservedState);
                Assert.Equal(endpoint.Url, host.ObservedEndpoint?.Url);
            }
            finally
            {
                Cleanup(updatedSource);
            }

            var unloaded = await fixture.Catalog.UnloadAsync(PluginId, cancellationToken);
            Assert.Equal(PluginStatus.Unloaded, unloaded);
            Assert.Equal(PluginStatus.Unloaded, fixture.Catalog.Current.Plugins[PluginId].Status);
            Assert.Equal(McpServerHostState.Listening, host.ObservedState);
            Assert.Equal(endpoint.Url, host.ObservedEndpoint?.Url);
            var afterUnload = await mcpClient.CallToolAsync("list_plugin_tools",
                new Dictionary<string, object?> { ["projectName"] = ProjectName }, cancellationToken: mcpTimeout.Token);
            Assert.NotEqual(true, afterUnload.IsError);
            Assert.DoesNotContain(CreateNote, Text(afterUnload), StringComparison.Ordinal);
            Assert.DoesNotContain(SlowNote, Text(afterUnload), StringComparison.Ordinal);
            var stale = await mcpClient.CallToolAsync("call_plugin_tool",
                new Dictionary<string, object?>
                {
                    ["projectName"] = ProjectName,
                    ["toolName"] = CreateNote,
                    ["arguments"] = JsonSerializer.SerializeToElement(new { name = "stale", body = "must not be created" }),
                }, cancellationToken: mcpTimeout.Token);
            Assert.Equal(true, stale.IsError);
            Assert.Contains("plugin_unavailable", Text(stale), StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(project.Directory, "assets", "stale.cfnote")));
            Assert.Equal(2, (await store.LoadAsync()).Nodes.Count(node => node.Type == CanvasNodeType.Plugin));

            page.WaitForAssertion(() =>
            {
                Assert.Equal(2, page.FindAll(".cf-plugin-unavailable").Count);
                Assert.All(page.FindAll(".cf-plugin-unavailable"), node =>
                    Assert.Contains("sample.cfnote:note", node.TextContent, StringComparison.Ordinal));
                Assert.Empty(page.FindAll("[data-field-id]"));
            });
            page.Find(".cf-btn-primary").Click();
            page.WaitForAssertion(() => Assert.Contains("Đã lưu lúc", page.Markup, StringComparison.Ordinal));
            var unavailableDocument = await store.LoadAsync();
            AssertUnavailableRoundTrip(unavailableDocument);
            var reloadedUnavailable = ui.Render<Canvas>(parameters => parameters.Add(p => p.ProjectName, ProjectName));
            reloadedUnavailable.WaitForAssertion(() => Assert.Equal(2, reloadedUnavailable.FindAll(".cf-plugin-unavailable").Count));
            AssertUnavailableRoundTrip(await store.LoadAsync());

            var reloaded = await fixture.Store.LoadInstalledAsync(cancellationToken);
            var reloadedDescriptor = Assert.Single(reloaded);
            Assert.Equal("1.0.1", reloadedDescriptor.Version);
            Assert.Equal(PluginStatus.Loaded, reloadedDescriptor.Status);
            Assert.Single(fixture.Catalog.Current.Handlers);
            Assert.Single(fixture.Catalog.Current.NodeSchemas);
            Assert.Equal(2, fixture.Catalog.Current.Tools.Count);
            Assert.Equal("Create a note asset and plugin node (updated).",
                fixture.Catalog.Current.Tools.Single(tool => tool.Name == CreateNote).Description);
            var restored = await registry.PreviewAsync(files, "assets/external-mcp.cfnote", cancellationToken);
            Assert.Equal(FilePreviewKind.Text, restored.Kind);
            Assert.Equal("Created through authenticated loopback MCP.", restored.TextContent);
            reloadedUnavailable.WaitForAssertion(() =>
            {
                Assert.Empty(reloadedUnavailable.FindAll(".cf-plugin-unavailable"));
                Assert.Equal(2, reloadedUnavailable.FindAll("[data-field-id='body']").Count);
            });
            var restoredDocument = await store.LoadAsync();
            AssertUnavailableRoundTrip(restoredDocument);
            output.WriteLine("ACCEPTANCE_JSON " + JsonSerializer.Serialize(new
            {
                schema = "creatorflow.m6.1b.sample-plugin.v1",
                status = "PASS",
                assemblyLoading = "real",
                installLoad = new { handlers = 1, nodeSchemas = 1, tools = 2 },
                cfnotePreview = new { path = "assets/preview.cfnote", kind = "Text" },
                agentTool = new { name = CreateNote, path = "assets/agent-direct.cfnote", nodes = 1 },
                nodeRoundTrip = new { renderedNodes = 2, savedWhileUnavailable = true, rendererRestored = true },
                externalMcp = new
                {
                    transport = "authenticated-loopback-streamable-http",
                    listTool = "list_plugin_tools",
                    callTool = "call_plugin_tool",
                    path = "assets/external-mcp.cfnote",
                    nodes = 2,
                    listenerRebind = false,
                    afterUnloadList = "empty",
                    afterUnloadCall = "plugin_unavailable",
                },
                liveUpdate = new { from = "1.0.0", to = "1.0.1" },
                unloadReload = new { unload = "Unloaded", reload = "Loaded", version = "1.0.1" },
                honestPending = new { heldLease = "UnloadPending", afterRelease = "Unloaded", recordedAsUnloadedWhilePending = false },
            }));
        }

        using (var heldLease = fixture.Catalog.AcquireTool(SlowNote, cancellationToken))
        {
            var pending = await fixture.Store.DisableAsync(PluginId, cancellationToken);
            Assert.Equal(PluginStatus.UnloadPending, pending);
            Assert.Equal(PluginStatus.UnloadPending, fixture.Catalog.Current.Plugins[PluginId].Status);
            Assert.Empty(fixture.Catalog.Current.Handlers);
            Assert.Empty(fixture.Catalog.Current.NodeSchemas);
            Assert.Empty(fixture.Catalog.Current.Tools);
            Assert.False(fixture.LoadSettings().Plugins[0].Enabled);
            heldLease.Dispose();
            Assert.Equal(PluginStatus.Unloaded, await AwaitUnloadedAsync(fixture.Catalog, cancellationToken));
            Assert.Equal(PluginStatus.Unloaded, fixture.Catalog.Current.Plugins[PluginId].Status);
        }
    }

    private static void AssertUnavailableRoundTrip(CanvasDocument document)
    {
        var plugin = Assert.Single(document.Nodes.Where(node => node.Type == CanvasNodeType.Plugin),
            node => node.Data.PluginProperties["asset_path"]!.GetValue<string>() == "assets/agent-direct.cfnote");
        Assert.Equal(123, plugin.X);
        Assert.Equal(234, plugin.Y);
        Assert.Equal(CanvasNodeType.Plugin, plugin.Type);
        Assert.Equal("sample.cfnote:note", plugin.Data.PluginType);
        Assert.Equal(1, plugin.Data.PluginSchemaVersion);
        Assert.Equal("Edited through the built-in schema renderer.", plugin.Data.PluginProperties["body"]!.GetValue<string>());
        Assert.Equal("assets/agent-direct.cfnote", plugin.Data.PluginProperties["asset_path"]!.GetValue<string>());
        Assert.Equal("unknown", plugin.Data.PluginProperties["future"]!.AsObject()["keep"]!.GetValue<string>());
        Assert.Equal(2, document.Nodes.Count(node => node.Type == CanvasNodeType.Plugin));
        var edge = Assert.Single(document.Edges);
        Assert.Equal(plugin.Id, edge.Source);
        Assert.Equal(CanvasNodeType.Text, Assert.Single(document.Nodes, node => node.Id == edge.Target).Type);
    }

    private static string Text(CallToolResult result) =>
        Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text ?? "";

    private static async Task<Fixture> CreateFixtureAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-plugin-acceptance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var settingsPath = Path.Combine(root, "settings.json");
        var settings = AppSettings.Load(settingsPath);
        return await Task.FromResult(new Fixture(root, settingsPath, settings));
    }

    private static async Task EditManifestAsync(string package, Action<JsonObject> edit)
    {
        var path = Path.Combine(package, "plugin.json");
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        edit(manifest);
        await File.WriteAllTextAsync(path, manifest.ToJsonString());
    }

    private static async Task<PluginStatus> AwaitUnloadedAsync(
        PluginCatalog catalog,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (true)
        {
            var status = await catalog.UnloadAsync(PluginId, timeout.Token);
            if (status == PluginStatus.Unloaded) return status;
            await Task.Delay(10, timeout.Token);
        }
    }

    private static void Cleanup(string? path)
    {
        if (path is not null && Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    private sealed class DiagramCanvasStub : ComponentBase
    {
        [CascadingParameter]
        public BlazorDiagram? Diagram { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            foreach (var model in Diagram?.Nodes.OfType<CanvasNodeModel>() ?? [])
            {
                builder.OpenComponent<CanvasNodeWidget>(0);
                builder.AddAttribute(1, nameof(CanvasNodeWidget.Node), model);
                builder.CloseComponent();
            }
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal Fixture(string root, string settingsPath, AppSettings settings)
        {
            Root = root;
            SettingsPath = settingsPath;
            Settings = settings;
            Catalog = new PluginCatalog();
            Store = new PluginPackageStore(settings, Catalog);
            Projects = new ProjectStore(Path.Combine(root, "workspaces"));
        }

        public string Root { get; }
        public string SettingsPath { get; }
        public AppSettings Settings { get; }
        public PluginCatalog Catalog { get; }
        public PluginPackageStore Store { get; }
        public ProjectStore Projects { get; }

        public static Task<Fixture> CreateAsync() => CreateFixtureAsync();
        public AppSettings LoadSettings() => AppSettings.Load(SettingsPath);

        public string CopySamplePackage()
        {
            var destination = Path.Combine(Root, "source-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(SamplePackage))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
            return destination;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var descriptor in Catalog.Current.Plugins.Values.ToArray())
            {
                if (descriptor.Status == PluginStatus.Unloaded) continue;
                Assert.Equal(PluginStatus.Unloaded,
                    await Catalog.UnloadAsync(descriptor.Id).WaitAsync(TimeSpan.FromSeconds(12), TestContext.Current.CancellationToken));
            }

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (true)
            {
                try
                {
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                    GC.WaitForPendingFinalizers();
                    Cleanup(Root);
                    return;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Temp cleanup may briefly race the released sample's file handles; never mask an unload failure.
                    if (DateTime.UtcNow >= deadline) return;
                    await Task.Delay(10, TestContext.Current.CancellationToken);
                }
            }
        }
    }
}
