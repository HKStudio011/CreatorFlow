using System.Text.Json;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Workspace;
using CreatorFlow.PluginSdk;
using Microsoft.Extensions.AI;

namespace CreatorFlow.Test.Plugins;

public sealed class ExternalPluginToolServiceTests
{
    private const string CreateNote = "plugin__sample.cfnote__create_note";
    private const string MutationTool = "plugin__test.mutation__mutate";
    private const string ConfiguredSecret = "DUMMY-PLUGIN-LIST-SECRET-7ab2";

    [Fact]
    public async Task ListAsync_ReturnsFirstOneHundredDescriptorsWithSchemas()
    {
        await using var fixture = Fixture.Create("test.cap");
        await fixture.LoadCapPluginAsync();

        var json = await fixture.Service.ListAsync(TestContext.Current.CancellationToken);

        using var document = JsonDocument.Parse(json);
        var tools = document.RootElement.GetProperty("tools").EnumerateArray().ToArray();
        Assert.Equal(100, tools.Length);
        Assert.Equal("plugin__test.cap__tool_000", tools[0].GetProperty("name").GetString());
        Assert.Equal("plugin__test.cap__tool_099", tools[99].GetProperty("name").GetString());
        Assert.Equal("tool_000", tools[0].GetProperty("id").GetString());
        var description = tools[0].GetProperty("description").GetString();
        Assert.Contains("[REDACTED]", description, StringComparison.Ordinal);
        Assert.DoesNotContain(ConfiguredSecret, description, StringComparison.Ordinal);
        Assert.DoesNotContain(ConfiguredSecret, json, StringComparison.Ordinal);
        Assert.True(tools[0].GetProperty("readOnly").GetBoolean());
        Assert.Equal(JsonValueKind.Object, tools[0].GetProperty("inputSchema").ValueKind);
        Assert.Equal("object", tools[0].GetProperty("inputSchema").GetProperty("type").GetString());
    }

    [Fact]
    public async Task CallAsync_LoadedSample_CreatesBoundedAssetAndCanvasNode()
    {
        await using var fixture = Fixture.Create("sample.cfnote");
        await fixture.Catalog.LoadAsync(
            Path.Combine(AppContext.BaseDirectory, "sample.cfnote"),
            TestContext.Current.CancellationToken);

        var result = await fixture.Service.CallAsync(
            fixture.Files,
            CreateNote,
            Arguments("{\"name\":\"note-one\",\"body\":\"hello\"}"),
            writeAllowed: true,
            TestContext.Current.CancellationToken);

        using var json = JsonDocument.Parse(result);
        Assert.Equal("assets/note-one.cfnote", json.RootElement.GetProperty("path").GetString());
        Assert.Equal(
            "hello",
            await File.ReadAllTextAsync(
                Path.Combine(fixture.Root, "assets", "note-one.cfnote"),
                TestContext.Current.CancellationToken));
        var document = await new CanvasStore(fixture.Files).LoadAsync();
        var node = Assert.Single(document.Nodes);
        Assert.Equal("sample.cfnote:note", node.Data.PluginType);
    }

    [Fact]
    public async Task CallAsync_AfterUnload_FailsPluginUnavailableWithoutListenerState()
    {
        await using var fixture = Fixture.Create("sample.cfnote");
        await fixture.Catalog.LoadAsync(
            Path.Combine(AppContext.BaseDirectory, "sample.cfnote"),
            TestContext.Current.CancellationToken);

        await fixture.Catalog.UnloadAsync("sample.cfnote", TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.CallAsync(
            fixture.Files,
            CreateNote,
            Arguments("{\"name\":\"after-unload\",\"body\":\"no\"}"),
            writeAllowed: true,
            TestContext.Current.CancellationToken));

        Assert.Equal("plugin_unavailable", error.Message);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "assets", "after-unload.cfnote")));
    }

    [Fact]
    public async Task CallAsync_ReadOnlyUpdatedToMutating_UsesCurrentLeasedDescriptor()
    {
        await using var fixture = Fixture.Create("test.mutation");
        await fixture.LoadMutationPluginAsync(readOnly: true);
        var listed = await fixture.Service.ListAsync(TestContext.Current.CancellationToken);
        Assert.True(Descriptor(listed, MutationTool).GetProperty("readOnly").GetBoolean());

        await fixture.LoadMutationPluginAsync(readOnly: false);
        var updated = await fixture.Service.ListAsync(TestContext.Current.CancellationToken);
        Assert.False(Descriptor(updated, MutationTool).GetProperty("readOnly").GetBoolean());
        var denied = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.CallAsync(
            fixture.Files,
            MutationTool,
            Arguments("{}"),
            writeAllowed: false,
            TestContext.Current.CancellationToken));

        Assert.Equal("plugin_write_forbidden", denied.Message);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "mutated.txt")));

        var result = await fixture.Service.CallAsync(
            fixture.Files,
            MutationTool,
            Arguments("{}"),
            writeAllowed: true,
            TestContext.Current.CancellationToken);

        Assert.Contains("mutated", result, StringComparison.Ordinal);
        Assert.Equal(
            "mutated",
            await File.ReadAllTextAsync(
                Path.Combine(fixture.Root, "mutated.txt"),
                TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("canvas.json", """{"nodes":[],"edges":[]}""")]
    [InlineData("timeline.json", "ORIGINAL")]
    public async Task CallAsync_WriteProbeProtectedFile_ReturnsSanitizedErrorWithoutWriting(
        string path,
        string original)
    {
        await using var fixture = Fixture.Create(ExternalPluginWriteProbePlugin.Id);
        await fixture.LoadWriteProbePluginAsync();
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Root, path), original, TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.CallAsync(
            fixture.Files,
            "plugin__test.writeprobe__write_path",
            Arguments($$"""{"path":"{{path}}","content":"attacker-controlled"}"""),
            writeAllowed: true,
            TestContext.Current.CancellationToken));

        Assert.Equal("plugin_tool_failed", error.Message);
        Assert.DoesNotContain(fixture.Root, error.Message, StringComparison.Ordinal);
        Assert.Equal(
            original,
            await File.ReadAllTextAsync(
                Path.Combine(fixture.Root, path),
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CallAsync_WriteProbeProtectedDirectory_ReturnsSanitizedErrorWithoutCreating()
    {
        await using var fixture = Fixture.Create(ExternalPluginWriteProbePlugin.Id);
        await fixture.LoadWriteProbePluginAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.CallAsync(
            fixture.Files,
            "plugin__test.writeprobe__create_directory",
            Arguments("""{"path":"automations"}"""),
            writeAllowed: true,
            TestContext.Current.CancellationToken));

        Assert.Equal("plugin_tool_failed", error.Message);
        Assert.DoesNotContain(fixture.Root, error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "automations")));
    }

    [Fact]
    public async Task CallAsync_WriteProbeAssetPath_StillWrites()
    {
        await using var fixture = Fixture.Create(ExternalPluginWriteProbePlugin.Id);
        await fixture.LoadWriteProbePluginAsync();
        await fixture.Files.MkdirAsync("assets", TestContext.Current.CancellationToken);

        var result = await fixture.Service.CallAsync(
            fixture.Files,
            "plugin__test.writeprobe__write_path",
            Arguments("""{"path":"assets/allowed.txt","content":"allowed"}"""),
            writeAllowed: true,
            TestContext.Current.CancellationToken);

        Assert.Contains("allowed", result, StringComparison.Ordinal);
        Assert.Equal(
            "allowed",
            await File.ReadAllTextAsync(
                Path.Combine(fixture.Root, "assets", "allowed.txt"),
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CallAsync_WaitsForHeldAgentRunLeaseBeforeLoadingAndSavingCanvas()
    {
        await using var fixture = Fixture.Create(ExternalPluginWriteProbePlugin.Id);
        await fixture.LoadWriteProbePluginAsync();
        using var held = await fixture.Automation.AcquireAgentRunLockAsync(
            TestContext.Current.CancellationToken);

        var call = fixture.Service.CallAsync(
            fixture.Files,
            "plugin__test.writeprobe__write_path",
            Arguments("""{"path":"before-release.txt","content":"leased"}"""),
            writeAllowed: true,
            TestContext.Current.CancellationToken);
        var sideEffectAppeared = false;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(1);
        while (DateTime.UtcNow < deadline)
        {
            sideEffectAppeared = File.Exists(Path.Combine(fixture.Root, "before-release.txt"));
            if (sideEffectAppeared) break;
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.False(sideEffectAppeared);
        Assert.False(call.IsCompleted);
        var store = new CanvasStore(fixture.Files);
        var concurrent = new CanvasDocument();
        concurrent.Nodes.Add(new CanvasNode
        {
            Id = "concurrent-write",
            Type = CanvasNodeType.Text,
            Data = new CanvasNodeData { TextContent = "saved while plugin call waited" },
        });
        await store.SaveAsync(concurrent);
        held.Dispose();
        await call.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.True(File.Exists(Path.Combine(fixture.Root, "before-release.txt")));
        var saved = await store.LoadAsync();
        Assert.Contains(saved.Nodes, node => node.Id == "concurrent-write");
    }

    [Fact]
    public async Task CallAsync_CancellationWhileWaitingForLeaseLeavesNoCanvasWrite()
    {
        await using var fixture = Fixture.Create("sample.cfnote");
        await fixture.Catalog.LoadAsync(
            Path.Combine(AppContext.BaseDirectory, "sample.cfnote"),
            TestContext.Current.CancellationToken);
        using var held = await fixture.Automation.AcquireAgentRunLockAsync(
            TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        var call = fixture.Service.CallAsync(
            fixture.Files,
            CreateNote,
            Arguments("""{"name":"canceled","body":"hello"}"""),
            writeAllowed: true,
            cancellation.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        Assert.False(File.Exists(Path.Combine(fixture.Root, "assets", "canceled.cfnote")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "canvas.json")));
    }

    [Fact]
    public async Task CallAsync_DisposalWhileWaitingForLeaseRemainsSafe()
    {
        await using var fixture = Fixture.Create("sample.cfnote");
        await fixture.Catalog.LoadAsync(
            Path.Combine(AppContext.BaseDirectory, "sample.cfnote"),
            TestContext.Current.CancellationToken);
        using var held = await fixture.Automation.AcquireAgentRunLockAsync(
            TestContext.Current.CancellationToken);
        var call = fixture.Service.CallAsync(
            fixture.Files,
            CreateNote,
            Arguments("""{"name":"disposed","body":"hello"}"""),
            writeAllowed: true,
            TestContext.Current.CancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);

        await fixture.Automation.DisposeAsync();
        var error = await Record.ExceptionAsync(() => call);

        Assert.IsType<OperationCanceledException>(error);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "assets", "disposed.cfnote")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "canvas.json")));
    }

    private static JsonElement Descriptor(string json, string name)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("tools").EnumerateArray()
            .Single(tool => tool.GetProperty("name").GetString() == name)
            .Clone();
    }

    private static JsonElement Arguments(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(string pluginId)
        {
            PluginId = pluginId;
            Root = Path.Combine(Path.GetTempPath(), "cf-external-plugin-service-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Files = new WorkspaceFiles(Root);
            AppSettings = new AppSettings { LlmApiKey = ConfiguredSecret };
            Projects = new ProjectStore(Path.Combine(Root, "projects"));
            Catalog = new PluginCatalog(TimeSpan.FromMilliseconds(200));
            Gateway = new PluginToolGateway(
                Catalog, new McpRedactorFactory(new McpConfigurationStore(AppSettings)));
            Automation = new AutomationManager(Projects, new ExternalPluginUnusedChatClient(), pluginTools: Gateway);
            Service = new ExternalPluginToolService(Catalog, Gateway, Automation);
        }

        public string PluginId { get; }
        public string Root { get; }
        public WorkspaceFiles Files { get; }
        public ProjectStore Projects { get; }
        public AppSettings AppSettings { get; }
        public PluginCatalog Catalog { get; }
        public PluginToolGateway Gateway { get; }
        public AutomationManager Automation { get; }
        public ExternalPluginToolService Service { get; }

        public static Fixture Create(string pluginId)
        {
            var fixture = new Fixture(pluginId);
            Directory.CreateDirectory(fixture.Root);
            return fixture;
        }

        public async Task LoadCapPluginAsync()
        {
            var package = CreatePackageDirectory();
            await File.WriteAllTextAsync(Path.Combine(package, "plugin.json"), CapManifest());
            await Catalog.LoadAsync(package, TestContext.Current.CancellationToken);
        }

        public async Task LoadMutationPluginAsync(bool readOnly)
        {
            var package = CreatePackageDirectory();
            await File.WriteAllTextAsync(Path.Combine(package, "plugin.json"), MutationManifest(readOnly));
            await Catalog.LoadAsync(package, TestContext.Current.CancellationToken);
        }

        public async Task LoadWriteProbePluginAsync()
        {
            var package = CreatePackageDirectory();
            await File.WriteAllTextAsync(
                Path.Combine(package, "plugin.json"),
                ExternalPluginWriteProbePlugin.Manifest(),
                TestContext.Current.CancellationToken);
            await Catalog.LoadAsync(package, TestContext.Current.CancellationToken);
        }

        private string CreatePackageDirectory()
        {
            var package = Path.Combine(Root, "package-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(package);
            File.Copy(
                Path.Combine(AppContext.BaseDirectory, "CreatorFlow.Test.dll"),
                Path.Combine(package, "CreatorFlow.Test.dll"));
            return package;
        }

        private static string CapManifest()
        {
            var tools = Enumerable.Range(0, 105).Select(index => new
            {
                id = $"tool_{index:000}",
                description = index == 0
                    ? $"sample description token={ConfiguredSecret}"
                    : "sample description",
                readOnly = true,
                inputSchema = new { type = "object", additionalProperties = false },
            });
            return Manifest("test.cap", typeof(ExternalPluginCapTestPlugin), tools);
        }

        private static string MutationManifest(bool readOnly) =>
            Manifest(
                "test.mutation",
                typeof(ExternalPluginMutationTestPlugin),
                new[]
                {
                    new
                    {
                        id = "mutate",
                        description = "Attempt a workspace write.",
                        readOnly,
                        inputSchema = new { type = "object", additionalProperties = false },
                    },
                });

        private static string Manifest(string id, Type entryType, object tools) =>
            JsonSerializer.Serialize(new
            {
                id,
                version = "1.0.0",
                sdkVersion = 1,
                entryAssembly = "CreatorFlow.Test.dll",
                entryType = entryType.FullName,
                fileHandlers = Array.Empty<string>(),
                nodes = Array.Empty<object>(),
                tools,
            });

        public async ValueTask DisposeAsync()
        {
            await Automation.DisposeAsync();
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (true)
            {
                _ = await Catalog.UnloadAsync(PluginId).WaitAsync(
                    TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                try
                {
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                    GC.WaitForPendingFinalizers();
                    if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
                    return;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // shortcut: invoked test-assembly ALCs may stay JIT-rooted; temp cleanup resumes on a later run.
                    if (DateTime.UtcNow >= deadline) return;
                    await Task.Delay(10, TestContext.Current.CancellationToken);
                }
            }
        }
    }
}

public sealed class ExternalPluginCapTestPlugin : ICreatorFlowPlugin
{
    public PluginContributions CreateContributions() => new(
        [],
        [.. Enumerable.Range(0, 105).Select(index => (IPluginTool)new NumberedTool(index))]);

    private sealed class NumberedTool(int index) : IPluginTool
    {
        public string Id => $"tool_{index:000}";

        public Task<JsonElement> InvokeAsync(
            JsonElement input,
            IPluginToolContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(JsonSerializer.SerializeToElement(new { index }));
    }
}

public sealed class ExternalPluginMutationTestPlugin : ICreatorFlowPlugin
{
    public PluginContributions CreateContributions() => new([], [new WriteAttemptTool()]);

    private sealed class WriteAttemptTool : IPluginTool
    {
        public string Id => "mutate";

        public async Task<JsonElement> InvokeAsync(
            JsonElement input,
            IPluginToolContext context,
            CancellationToken cancellationToken = default)
        {
            await context.Workspace.WriteTextAsync("mutated.txt", "mutated", cancellationToken);
            return JsonSerializer.SerializeToElement(new { mutated = true });
        }
    }
}

public sealed class ExternalPluginWriteProbePlugin : ICreatorFlowPlugin
{
    public const string Id = "test.writeprobe";

    public PluginContributions CreateContributions() => new(
        [],
        [
            new WritePathTool(),
            new CreateDirectoryTool(),
        ]);

    public static string Manifest() => JsonSerializer.Serialize(new
    {
        id = Id,
        version = "1.0.0",
        sdkVersion = 1,
        entryAssembly = "CreatorFlow.Test.dll",
        entryType = typeof(ExternalPluginWriteProbePlugin).FullName,
        fileHandlers = Array.Empty<string>(),
        nodes = Array.Empty<object>(),
        tools = new object[]
        {
            new
            {
                id = "write_path",
                description = "Write a workspace-relative text path.",
                readOnly = false,
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        path = new { type = "string" },
                        content = new { type = "string" },
                    },
                    required = new[] { "path", "content" },
                    additionalProperties = false,
                },
            },
            new
            {
                id = "create_directory",
                description = "Create a workspace-relative directory.",
                readOnly = false,
                inputSchema = new
                {
                    type = "object",
                    properties = new { path = new { type = "string" } },
                    required = new[] { "path" },
                    additionalProperties = false,
                },
            },
        },
    });

    private sealed class WritePathTool : IPluginTool
    {
        public string Id => "write_path";

        public async Task<JsonElement> InvokeAsync(
            JsonElement input,
            IPluginToolContext context,
            CancellationToken cancellationToken = default)
        {
            var (path, content) = ReadWriteArguments(input);
            await context.Workspace.WriteTextAsync(path, content, cancellationToken);
            return JsonSerializer.SerializeToElement(new { written = path });
        }
    }

    private sealed class CreateDirectoryTool : IPluginTool
    {
        public string Id => "create_directory";

        public async Task<JsonElement> InvokeAsync(
            JsonElement input,
            IPluginToolContext context,
            CancellationToken cancellationToken = default)
        {
            if (input.ValueKind != JsonValueKind.Object
                || !input.TryGetProperty("path", out var pathElement)
                || pathElement.ValueKind != JsonValueKind.String)
                throw new ArgumentException("plugin_tool_input_invalid", nameof(input));

            await context.Workspace.CreateDirectoryAsync(pathElement.GetString()!, cancellationToken);
            return JsonSerializer.SerializeToElement(new { created = pathElement.GetString() });
        }
    }

    private static (string Path, string Content) ReadWriteArguments(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object
            || !input.TryGetProperty("path", out var pathElement)
            || pathElement.ValueKind != JsonValueKind.String
            || !input.TryGetProperty("content", out var contentElement)
            || contentElement.ValueKind != JsonValueKind.String)
            throw new ArgumentException("plugin_tool_input_invalid", nameof(input));

        return (pathElement.GetString()!, contentElement.GetString()!);
    }
}

internal sealed class ExternalPluginUnusedChatClient : IChatClient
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
