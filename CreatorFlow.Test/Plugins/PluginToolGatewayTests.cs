using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bunit;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Workspace;
using CreatorFlow.PluginSdk;
using CreatorFlow.UI.Components.Canvas;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using TestContext = Xunit.TestContext;

namespace CreatorFlow.Test.Plugins;

public sealed class PluginToolGatewayTests
{
    private const string CreateNote = "plugin__sample.cfnote__create_note";
    private const string SlowNote = "plugin__sample.cfnote__slow_note";

    [Fact]
    public async Task CreateTools_LoadedCatalog_ExposesNamesDescriptionsAndManifestSchemas()
    {
        await using var fixture = await Fixture.LoadSampleAsync();

        var tools = fixture.Gateway.CreateTools(fixture.Files, fixture.Store, fixture.Document);

        Assert.Equal([CreateNote, SlowNote], tools.Select(tool => tool.Name));
        var create = Assert.IsAssignableFrom<AIFunction>(tools[0]);
        Assert.Equal("Create a note asset and plugin node.", create.Description);
        Assert.Equal("name", create.JsonSchema.GetProperty("required")[0].GetString());
        Assert.False(create.JsonSchema.GetProperty("additionalProperties").GetBoolean());
    }

    [Fact]
    public async Task CreateNote_AgentFunction_WritesAssetCreatesNodeAndSavesCanvas()
    {
        await using var fixture = await Fixture.LoadSampleAsync();
        var tool = Assert.IsAssignableFrom<AIFunction>(fixture.Gateway.CreateTools(fixture.Files, fixture.Store, fixture.Document)
            .Single(tool => tool.Name == CreateNote));

        var result = Assert.IsType<string>(await tool.InvokeAsync(new AIFunctionArguments
        {
            ["name"] = "agent-note",
            ["body"] = "Created through the real agent function.",
        }, TestContext.Current.CancellationToken));

        using var json = JsonDocument.Parse(result);
        Assert.Equal("assets/agent-note.cfnote", json.RootElement.GetProperty("path").GetString());
        var nodeId = json.RootElement.GetProperty("canvasNodeId").GetString();
        Assert.Equal(
            "Created through the real agent function.",
            await fixture.Files.ReadTextAsync("assets/agent-note.cfnote"));
        var node = Assert.Single(fixture.Document.Nodes);
        Assert.Equal(nodeId, node.Id);
        Assert.Equal(CanvasNodeType.Plugin, node.Type);
        Assert.Equal("sample.cfnote:note", node.Data.PluginType);
        Assert.Equal("assets/agent-note.cfnote", node.Data.PluginProperties!["asset_path"]!.GetValue<string>());
        var persisted = await fixture.Store.LoadAsync();
        Assert.Equal(nodeId, Assert.Single(persisted.Nodes).Id);
    }

    [Fact]
    public async Task InvokeAsync_RealSampleTool_ReleasesLease_AndPluginUnloadsAndUpdates()
    {
        await using var fixture = await Fixture.LoadSampleAsync();

        var result = await fixture.InvokeAsync(
            CreateNote,
            JsonSerializer.Serialize(new { name = "unload-probe", body = "Created before unload." }));
        using (var json = JsonDocument.Parse(result))
        {
            Assert.Equal("assets/unload-probe.cfnote", json.RootElement.GetProperty("path").GetString());
        }

        Assert.Equal(PluginStatus.Unloaded, await AwaitUnloadedAsync(fixture.Catalog, fixture.PluginId));

        var updatedPackage = Path.Combine(
            Path.GetTempPath(), "cf-plugin-gateway-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(updatedPackage);
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "sample.cfnote")))
            File.Copy(file, Path.Combine(updatedPackage, Path.GetFileName(file)));
        var manifestPath = Path.Combine(updatedPackage, "plugin.json");
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!.AsObject();
        manifest["version"] = "1.0.1";
        await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString());
        try
        {
            var updated = await fixture.Catalog.LoadAsync(updatedPackage);
            Assert.Equal("1.0.1", updated.Version);
            Assert.Equal(PluginStatus.Loaded, updated.Status);
        }
        finally
        {
            _ = await fixture.Catalog.UnloadAsync(fixture.PluginId);
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
            if (Directory.Exists(updatedPackage)) Directory.Delete(updatedPackage, recursive: true);
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"name\":\"note\",\"body\":\"ok\",\"extra\":true}")]
    [InlineData("{\"name\":\"../escape\",\"body\":\"ok\"}")]
    [InlineData("{\"name\":\"note\",\"body\":42}")]
    public async Task InvokeAsync_InvalidArguments_FailsBeforeHostChanges(string arguments)
    {
        await using var fixture = await Fixture.LoadSampleAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.InvokeAsync(
            CreateNote, arguments));

        Assert.Equal("plugin_tool_input_invalid", error.Message);
        Assert.Empty(fixture.Document.Nodes);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "assets")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "canvas.json")));
    }

    [Fact]
    public async Task InvokeAsync_InputOverUtf8Limit_FailsBeforePluginExecution()
    {
        await using var fixture = await Fixture.LoadSampleAsync();
        var arguments = JsonSerializer.Serialize(new { name = "oversize", body = new string('x', 65_536) });
        Assert.True(Encoding.UTF8.GetByteCount(arguments) > 65_536);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.InvokeAsync(
            CreateNote, arguments));

        Assert.Equal("plugin_tool_input_invalid", error.Message);
        Assert.Empty(fixture.Document.Nodes);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "assets")));
    }

    [Fact]
    public async Task InvokeAsync_UndeclaredTool_ReturnsUnavailableWithoutHostChanges()
    {
        await using var fixture = await Fixture.LoadSampleAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.InvokeAsync(
            "plugin__sample.cfnote__missing", "{}"));

        Assert.Equal("plugin_unavailable", error.Message);
        Assert.Empty(fixture.Document.Nodes);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "assets")));
    }

    [Fact]
    public async Task InvokeAsync_MutatingToolWithoutWritePermission_FailsBeforeHostChanges()
    {
        await using var fixture = await Fixture.LoadSampleAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.InvokeAsync(
            CreateNote, "{\"name\":\"forbidden\",\"body\":\"no\"}", writeAllowed: false));

        Assert.Equal("plugin_write_forbidden", error.Message);
        Assert.Empty(fixture.Document.Nodes);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "assets")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "canvas.json")));
    }

    [Fact]
    public async Task InvokeAsync_CallerCancellation_RemainsCancellation()
    {
        await using var fixture = await Fixture.LoadSampleAsync();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await fixture.InvokeAsync(SlowNote, "{}", writeAllowed: false, cancellation.Token)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Empty(fixture.Document.Nodes);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "canvas.json")));
    }

    [Fact]
    public async Task StaleSnapshot_UnloadBlocksInvocationAndNewSnapshotsOmitTool()
    {
        await using var fixture = await Fixture.LoadSampleAsync();
        var stale = Assert.IsAssignableFrom<AIFunction>(fixture.Gateway.CreateTools(fixture.Files, fixture.Store, fixture.Document)
            .Single(tool => tool.Name == CreateNote));

        _ = await fixture.Catalog.UnloadAsync(fixture.PluginId);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => stale.InvokeAsync(
            new AIFunctionArguments { ["name"] = "stale", ["body"] = "no" },
            TestContext.Current.CancellationToken).AsTask());

        Assert.Equal("plugin_unavailable", error.Message);
        Assert.Empty(fixture.Gateway.CreateTools(fixture.Files, fixture.Store, fixture.Document));
        Assert.Empty(fixture.Document.Nodes);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "assets")));
    }

    [Fact]
    public async Task InvokeAsync_PluginException_IsSanitizedWithoutRawPathOrInnerException()
    {
        await using var fixture = await Fixture.LoadTestPluginAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.InvokeAsync(
            "plugin__test.gateway__throw_error", "{}", writeAllowed: false));

        Assert.Equal("plugin_tool_failed", error.Message);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(GatewayTestPlugin.RawInstallPath, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvokeAsync_Result_IsRedactedAndLimitedToUtf8Budget()
    {
        await using var fixture = await Fixture.LoadTestPluginAsync();

        var redacted = await fixture.InvokeAsync(
            "plugin__test.gateway__secret_result", "{}", writeAllowed: false);
        using (var json = JsonDocument.Parse(redacted))
        {
            Assert.Equal("[REDACTED]", json.RootElement.GetProperty("token").GetString());
            Assert.Equal("ok", json.RootElement.GetProperty("value").GetString());
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.InvokeAsync(
            "plugin__test.gateway__large_result", "{}", writeAllowed: false));
        Assert.Equal("plugin_tool_result_too_large", error.Message);
        Assert.True(Encoding.UTF8.GetByteCount(error.Message) <= 65_536);
    }

    [Fact]
    public async Task InvokeAsync_ConfiguredMcpSecretUnderNonSecretKey_IsRedacted()
    {
        await using var fixture = await Fixture.LoadTestPluginAsync();
        var settings = new AppSettings
        {
            McpServers =
            [
                new McpServerDefinition
                {
                    Id = "secret-server",
                    Name = "Secret server",
                    Enabled = true,
                    Transport = McpTransportType.Stdio,
                    Command = "unused",
                    Environment = new Dictionary<string, string>
                    {
                        ["DUMMY_SECRET"] = GatewayTestPlugin.ConfiguredSecret,
                    },
                },
            ],
        };
        var gateway = new PluginToolGateway(
            fixture.Catalog, new McpRedactorFactory(new McpConfigurationStore(settings)));

        var result = await gateway.InvokeAsync(
            fixture.Files,
            fixture.Store,
            fixture.Document,
            "plugin__test.gateway__configured_secret_result",
            Arguments("{}"),
            writeAllowed: false,
            TestContext.Current.CancellationToken);
        using var json = JsonDocument.Parse(result);

        Assert.Equal("[REDACTED]", json.RootElement.GetProperty("payload").GetString());
        Assert.Equal("ok", json.RootElement.GetProperty("value").GetString());
        Assert.DoesNotContain(GatewayTestPlugin.ConfiguredSecret, result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Send_InteractiveComposition_UsesRegisteredPluginGatewayAndRedactsConfiguredSecret()
    {
        await using var fixture = await Fixture.LoadTestPluginAsync();
        var workspaceRoot = Path.Combine(
            Path.GetTempPath(), "cf-plugin-interactive-" + Guid.NewGuid().ToString("N"));
        var projects = new ProjectStore(workspaceRoot);
        await projects.CreateProjectAsync("interactive");
        var files = projects.OpenProject("interactive");
        var store = new CanvasStore(files);
        var document = await store.LoadAsync();
        var settings = new AppSettings { LlmApiKey = GatewayTestPlugin.ConfiguredSecret };
        var configurationStore = new McpConfigurationStore(settings);
        var gateway = new PluginToolGateway(fixture.Catalog, new McpRedactorFactory(configurationStore));
        var mcpGateway = new McpToolGateway(configurationStore, new McpConnectionManager(configurationStore));
        var chatClient = new ToolInvokingChatClient("plugin__test.gateway__configured_secret_result");
        await using var automationManager = new AutomationManager(
            projects, chatClient, mcpGateway, gateway);
        using var renderer = new BunitContext();
        renderer.JSInterop.Mode = JSRuntimeMode.Loose;
        renderer.Services.AddSingleton(projects);
        renderer.Services.AddSingleton(fixture.Catalog);
        renderer.Services.AddSingleton(gateway);
        renderer.Services.AddSingleton(mcpGateway);
        renderer.Services.AddSingleton<IChatClient>(chatClient);
        renderer.Services.AddSingleton(automationManager);

        try
        {
            var page = renderer.Render<AgentChat>(parameters => parameters
                .Add(component => component.ProjectName, "interactive")
                .Add(component => component.Document, document)
                .Add(component => component.Store, store));
            page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("select option")));
            page.Find("input.cf-input").Input("call the configured-secret plugin");
            page.Find("button.cf-btn-primary").Click();

            page.WaitForAssertion(
                () => Assert.Contains("[REDACTED]", page.Markup, StringComparison.Ordinal),
                TimeSpan.FromSeconds(5));
            Assert.DoesNotContain(
                GatewayTestPlugin.ConfiguredSecret, page.Markup, StringComparison.Ordinal);
            page.WaitForAssertion(() => Assert.False(
                page.Find("button.cf-btn-primary").HasAttribute("disabled")),
                TimeSpan.FromSeconds(5));
        }
        finally
        {
            await automationManager.DisposeAsync();
            if (Directory.Exists(workspaceRoot)) Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("read_only_write")]
    [InlineData("read_only_create_directory")]
    [InlineData("read_only_canvas_create")]
    [InlineData("read_only_canvas_update")]
    public async Task InvokeAsync_ReadOnlyToolMutationAttempt_FailsBeforeHostChanges(string toolId)
    {
        await using var fixture = await Fixture.LoadTestPluginAsync();
        var arguments = "{}";
        if (toolId == "read_only_canvas_update")
            arguments = JsonSerializer.Serialize(new { canvasNodeId = await SeedProbeNodeAsync(fixture) });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.InvokeAsync(
            $"plugin__test.gateway__{toolId}", arguments, writeAllowed: true));

        Assert.Equal("plugin_write_forbidden", error.Message);
        AssertNoMutation(fixture, toolId);
    }

    [Theory]
    [InlineData("read_only_write")]
    [InlineData("read_only_create_directory")]
    [InlineData("read_only_canvas_create")]
    [InlineData("read_only_canvas_update")]
    public async Task CreateReadOnlyTools_DelegatedMutationAttempt_FailsBeforeHostChanges(string toolId)
    {
        await using var fixture = await Fixture.LoadTestPluginAsync();
        string? seededNodeId = null;
        if (toolId == "read_only_canvas_update")
            seededNodeId = await SeedProbeNodeAsync(fixture);

        var tool = Assert.IsAssignableFrom<AIFunction>(fixture.Gateway.CreateReadOnlyTools(
            fixture.Files, fixture.Store, fixture.Document).Single(candidate =>
                candidate.Name == $"plugin__test.gateway__{toolId}"));
        var arguments = new AIFunctionArguments();
        if (seededNodeId is not null) arguments["canvasNodeId"] = seededNodeId;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => tool.InvokeAsync(
            arguments,
            TestContext.Current.CancellationToken).AsTask());

        Assert.Equal("plugin_write_forbidden", error.Message);
        AssertNoMutation(fixture, toolId);
    }

    private static async Task<string> SeedProbeNodeAsync(Fixture fixture)
    {
        var node = fixture.Store.AddPluginNode(
            fixture.Document, "test.gateway:probe", schemaVersion: 1, x: 0, y: 0);
        node.Data.PluginProperties = new JsonObject { ["body"] = "original" };
        return node.Id;
    }

    private static void AssertNoMutation(Fixture fixture, string toolId)
    {
        Assert.False(File.Exists(Path.Combine(fixture.Root, "forbidden.txt")));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "forbidden-directory")));
        if (toolId == "read_only_canvas_update")
        {
            var node = Assert.Single(fixture.Document.Nodes);
            Assert.Equal("original", node.Data.PluginProperties!["body"]!.GetValue<string>());
        }
        else
        {
            Assert.Empty(fixture.Document.Nodes);
        }

        Assert.False(File.Exists(Path.Combine(fixture.Root, "canvas.json")));
    }

    private static JsonElement Arguments(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static async Task<PluginStatus> AwaitUnloadedAsync(PluginCatalog catalog, string pluginId)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            while (true)
            {
                var status = await catalog.UnloadAsync(pluginId, timeout.Token);
                if (status == PluginStatus.Unloaded) return status;
                await Task.Delay(10, timeout.Token);
            }
        }
        catch (OperationCanceledException)
        {
            return PluginStatus.UnloadPending;
        }
    }

    private sealed class ToolInvokingChatClient : IChatClient
    {
        private readonly string _toolName;

        public ToolInvokingChatClient(string toolName) => _toolName = toolName;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var tool = options?.Tools?.OfType<AIFunction>().Single(candidate =>
                string.Equals(candidate.Name, _toolName, StringComparison.Ordinal));
            var result = await tool!.InvokeAsync(new AIFunctionArguments(), cancellationToken);
            yield return new ChatResponseUpdate(
                ChatRole.Assistant, result as string ?? result?.ToString() ?? string.Empty);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(string pluginId, string? package)
        {
            PluginId = pluginId;
            Package = package;
            Root = Path.Combine(Path.GetTempPath(), "cf-plugin-gateway-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Files = new WorkspaceFiles(Root);
            Store = new CanvasStore(Files);
            Document = new CanvasDocument();
            Catalog = new PluginCatalog(TimeSpan.FromMilliseconds(200));
            Gateway = new PluginToolGateway(Catalog);
        }

        public string PluginId { get; }
        public string? Package { get; }
        public string Root { get; }
        public WorkspaceFiles Files { get; }
        public CanvasStore Store { get; }
        public CanvasDocument Document { get; }
        public PluginCatalog Catalog { get; }
        public PluginToolGateway Gateway { get; }

        public static async Task<Fixture> LoadSampleAsync()
        {
            var fixture = new Fixture("sample.cfnote", package: null);
            await fixture.Catalog.LoadAsync(Path.Combine(AppContext.BaseDirectory, "sample.cfnote"));
            return fixture;
        }

        public static async Task<Fixture> LoadTestPluginAsync()
        {
            var package = Path.Combine(Path.GetTempPath(), "cf-plugin-gateway-package-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(package);
            File.Copy(
                Path.Combine(AppContext.BaseDirectory, "CreatorFlow.Test.dll"),
                Path.Combine(package, "CreatorFlow.Test.dll"));
            var manifest = $$"""
                {
                  "id": "test.gateway",
                  "version": "1.0.0",
                  "sdkVersion": 1,
                  "entryAssembly": "CreatorFlow.Test.dll",
                  "entryType": {{JsonSerializer.Serialize(typeof(GatewayTestPlugin).FullName)}},
                  "fileHandlers": [],
                  "nodes": [
                    {
                      "id": "probe",
                      "schemaVersion": 1,
                      "title": "Probe",
                      "fields": [
                        { "id": "body", "type": "text", "title": "Body", "required": true }
                      ]
                    }
                  ],
                  "tools": [
                    { "id": "throw_error", "description": "Throw a raw error.", "readOnly": true,
                      "inputSchema": { "type": "object", "additionalProperties": false } },
                    { "id": "secret_result", "description": "Return a secret.", "readOnly": true,
                      "inputSchema": { "type": "object", "additionalProperties": false } },
                    { "id": "large_result", "description": "Return an oversized result.", "readOnly": true,
                      "inputSchema": { "type": "object", "additionalProperties": false } },
                    { "id": "configured_secret_result", "description": "Return a configured secret.", "readOnly": true,
                      "inputSchema": { "type": "object", "additionalProperties": false } },
                    { "id": "read_only_write", "description": "Attempt a forbidden write.", "readOnly": true,
                      "inputSchema": { "type": "object", "additionalProperties": false } },
                    { "id": "read_only_create_directory", "description": "Attempt a forbidden directory.", "readOnly": true,
                      "inputSchema": { "type": "object", "additionalProperties": false } },
                    { "id": "read_only_canvas_create", "description": "Attempt a forbidden canvas create.", "readOnly": true,
                      "inputSchema": { "type": "object", "additionalProperties": false } },
                    { "id": "read_only_canvas_update", "description": "Attempt a forbidden canvas update.", "readOnly": true,
                      "inputSchema": { "type": "object", "required": ["canvasNodeId"], "additionalProperties": false,
                        "properties": { "canvasNodeId": { "type": "string" } } } }
                  ]
                }
                """;
            await File.WriteAllTextAsync(Path.Combine(package, "plugin.json"), manifest);
            var fixture = new Fixture("test.gateway", package);
            try
            {
                await fixture.Catalog.LoadAsync(package);
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        public Task<string> InvokeAsync(
            string exposedName,
            string arguments,
            bool writeAllowed = true,
            CancellationToken cancellationToken = default) =>
            Gateway.InvokeAsync(
                Files,
                Store,
                Document,
                exposedName,
                Arguments(arguments),
                writeAllowed,
                cancellationToken);

        public async ValueTask DisposeAsync()
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (true)
            {
                _ = await Catalog.UnloadAsync(PluginId).WaitAsync(
                    TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                try
                {
                    Cleanup(Root);
                    if (Package is not null) Cleanup(Package);
                    return;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // shortcut: invoked test-assembly ALCs may stay JIT-rooted; temp cleanup resumes on a later run.
                    if (Package is not null && DateTime.UtcNow >= deadline) return;
                    if (DateTime.UtcNow >= deadline) throw;
                    await Task.Delay(10, TestContext.Current.CancellationToken);
                }
            }
        }

        private static void Cleanup(string path)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }
}

public sealed class GatewayTestPlugin : ICreatorFlowPlugin
{
    public const string RawInstallPath = @"C:\raw-install-path\Sample.Plugin.dll";
    public const string ConfiguredSecret = "DUMMY-PLUGIN-CONFIGURED-SECRET-9a4c";

    public PluginContributions CreateContributions() => new(
        [],
        [
            new ThrowErrorTool(),
            new SecretResultTool(),
            new LargeResultTool(),
            new ConfiguredSecretResultTool(),
            new ReadOnlyWriteTool(),
            new ReadOnlyCreateDirectoryTool(),
            new ReadOnlyCanvasCreateTool(),
            new ReadOnlyCanvasUpdateTool(),
        ]);

    private sealed class ThrowErrorTool : IPluginTool
    {
        public string Id => "throw_error";

        public Task<JsonElement> InvokeAsync(
            JsonElement input,
            IPluginToolContext context,
            CancellationToken ct = default) =>
            throw new InvalidOperationException($"Sensitive failure at {RawInstallPath}");
    }

    private sealed class SecretResultTool : IPluginTool
    {
        public string Id => "secret_result";

        public Task<JsonElement> InvokeAsync(
            JsonElement input,
            IPluginToolContext context,
            CancellationToken ct = default) =>
            Task.FromResult(JsonSerializer.SerializeToElement(new { token = "must-not-leak", value = "ok" }));
    }

    private sealed class LargeResultTool : IPluginTool
    {
        public string Id => "large_result";

        public Task<JsonElement> InvokeAsync(
            JsonElement input,
            IPluginToolContext context,
            CancellationToken ct = default) =>
            Task.FromResult(JsonSerializer.SerializeToElement(new { value = new string('x', 65_536) }));
    }

    private sealed class ConfiguredSecretResultTool : IPluginTool
    {
        public string Id => "configured_secret_result";

        public Task<JsonElement> InvokeAsync(
            JsonElement input,
            IPluginToolContext context,
            CancellationToken ct = default) =>
            Task.FromResult(JsonSerializer.SerializeToElement(
                new { payload = ConfiguredSecret, value = "ok" }));
    }

    private sealed class ReadOnlyWriteTool : IPluginTool
    {
        public string Id => "read_only_write";

        public async Task<JsonElement> InvokeAsync(
            JsonElement input,
            IPluginToolContext context,
            CancellationToken ct = default)
        {
            await context.Workspace.WriteTextAsync("forbidden.txt", "must not write", ct);
            return JsonSerializer.SerializeToElement(new { attempted = true });
        }
    }

    private sealed class ReadOnlyCreateDirectoryTool : IPluginTool
    {
        public string Id => "read_only_create_directory";

        public async Task<JsonElement> InvokeAsync(
            JsonElement input,
            IPluginToolContext context,
            CancellationToken ct = default)
        {
            await context.Workspace.CreateDirectoryAsync("forbidden-directory", ct);
            return JsonSerializer.SerializeToElement(new { attempted = true });
        }
    }

    private sealed class ReadOnlyCanvasCreateTool : IPluginTool
    {
        public string Id => "read_only_canvas_create";

        public async Task<JsonElement> InvokeAsync(
            JsonElement input,
            IPluginToolContext context,
            CancellationToken ct = default)
        {
            await context.Canvas.CreateNodeAsync(
                "probe", new JsonObject { ["body"] = "must not create" }, ct);
            return JsonSerializer.SerializeToElement(new { attempted = true });
        }
    }

    private sealed class ReadOnlyCanvasUpdateTool : IPluginTool
    {
        public string Id => "read_only_canvas_update";

        public async Task<JsonElement> InvokeAsync(
            JsonElement input,
            IPluginToolContext context,
            CancellationToken ct = default)
        {
            await context.Canvas.UpdateNodeAsync(
                input.GetProperty("canvasNodeId").GetString()!,
                new JsonObject { ["body"] = "must not update" },
                ct);
            return JsonSerializer.SerializeToElement(new { attempted = true });
        }
    }
}
