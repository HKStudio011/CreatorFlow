using System.Text.Json;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Workspace;
using CreatorFlow.PluginSdk;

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
            Catalog = new PluginCatalog(TimeSpan.FromMilliseconds(200));
            Gateway = new PluginToolGateway(
                Catalog, new McpRedactorFactory(new McpConfigurationStore(AppSettings)));
            Service = new ExternalPluginToolService(Catalog, Gateway);
        }

        public string PluginId { get; }
        public string Root { get; }
        public WorkspaceFiles Files { get; }
        public AppSettings AppSettings { get; }
        public PluginCatalog Catalog { get; }
        public PluginToolGateway Gateway { get; }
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
