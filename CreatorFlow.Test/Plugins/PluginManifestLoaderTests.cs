using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CreatorFlow.Core.Plugins;
using CreatorFlow.PluginSdk;

namespace CreatorFlow.Test.Plugins;

public class PluginManifestLoaderTests
{
    [Fact]
    public async Task ContractSurface_FakePluginCompilesAndInvokes()
    {
        var plugin = new FakePlugin();
        var contributions = plugin.CreateContributions();
        using var input = JsonDocument.Parse("{}");

        var result = await contributions.Tools.Single().InvokeAsync(
            input.RootElement,
            new FakeToolContext(),
            TestContext.Current.CancellationToken);

        Assert.Empty(contributions.FileHandlers);
        Assert.Equal("fake_tool", contributions.Tools.Single().Id);
        Assert.Equal(JsonValueKind.Object, result.ValueKind);
    }

    [Fact]
    public async Task ReadAsync_ValidManifest_ReturnsDeclaredContributionsWithoutLoadingAssembly()
    {
        var manifest = await ReadManifestAsync(ValidManifest());

        Assert.Equal("sample.cfnote", manifest.Id);
        Assert.Equal("1.0.0", manifest.Version);
        Assert.Equal(1, manifest.SdkVersion);
        Assert.Equal("Sample.Plugin.dll", manifest.EntryAssembly);
        Assert.Equal("Sample.Plugin.SamplePlugin", manifest.EntryType);
        Assert.Equal(["cfnote"], manifest.FileHandlers);

        var node = Assert.Single(manifest.Nodes);
        Assert.Equal("note", node.Id);
        Assert.Equal(1, node.SchemaVersion);
        Assert.Equal("Note", node.Title);
        Assert.Equal(2, node.Fields.Count);
        Assert.Equal("body", node.Fields[0].Id);
        Assert.Equal("text", node.Fields[0].Type);
        Assert.True(node.Fields[0].Required);
        Assert.Equal(["one", "two"], node.Fields[1].Options);

        var tool = Assert.Single(manifest.Tools);
        Assert.Equal("create_note", tool.Id);
        Assert.Equal("Create a note.", tool.Description);
        Assert.False(tool.ReadOnly);
        Assert.Equal("object", tool.InputSchema.GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \r\n\t")]
    [InlineData("{}")]
    public async Task ReadAsync_EmptyJson_ReturnsSanitizedManifestError(string content)
    {
        await AssertRawManifestInvalidAsync(content, "plugin_manifest_invalid");
    }

    [Theory]
    [InlineData(65_536, true)]
    [InlineData(65_537, false)]
    public async Task ReadAsync_ManifestUtf8ByteLimit_IsEnforced(int size, bool valid)
    {
        var json = ValidManifest().ToJsonString();
        json = json.PadRight(size, ' ');

        if (valid)
        {
            var manifest = await ReadRawManifestAsync(json);
            Assert.Equal("sample.cfnote", manifest.Id);
        }
        else
        {
            await AssertRawManifestInvalidAsync(json, "plugin_manifest_invalid");
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(-1)]
    public async Task ReadAsync_UnsupportedSdk_ReturnsSanitizedSdkError(int sdkVersion)
    {
        var manifest = ValidManifest();
        manifest["sdkVersion"] = sdkVersion;

        await AssertManifestInvalidAsync(manifest, "plugin_sdk_incompatible");
    }

    [Theory]
    [InlineData("plugin", "Sample.cfnote")]
    [InlineData("handler", "bad/id")]
    [InlineData("node", "bad:id")]
    [InlineData("tool", "bad__tool")]
    [InlineData("field", "Bad")]
    public async Task ReadAsync_NonCanonicalIds_ReturnManifestInvalid(string target, string id)
    {
        var manifest = ValidManifest();
        switch (target)
        {
            case "plugin": manifest["id"] = id; break;
            case "handler": manifest["fileHandlers"] = new JsonArray(id); break;
            case "node": manifest["nodes"]![0]!["id"] = id; break;
            case "tool": manifest["tools"]![0]!["id"] = id; break;
            case "field": manifest["nodes"]![0]!["fields"]![0]!["id"] = id; break;
        }

        await AssertManifestInvalidAsync(manifest, "plugin_manifest_invalid");
    }

    [Theory]
    [InlineData("1.0")]
    [InlineData("01.0.0")]
    [InlineData("v1.0.0")]
    public async Task ReadAsync_NonCanonicalVersion_ReturnsManifestInvalid(string version)
    {
        var manifest = ValidManifest();
        manifest["version"] = version;

        await AssertManifestInvalidAsync(manifest, "plugin_manifest_invalid");
    }

    [Theory]
    [InlineData("handler")]
    [InlineData("node")]
    [InlineData("tool")]
    public async Task ReadAsync_DuplicateContributionIds_ReturnManifestInvalid(string target)
    {
        var manifest = ValidManifest();
        switch (target)
        {
            case "handler":
                manifest["fileHandlers"] = new JsonArray("cfnote", "cfnote");
                break;
            case "node":
                var node = manifest["nodes"]![0]!;
                manifest["nodes"] = new JsonArray(node.DeepClone(), node.DeepClone());
                break;
            case "tool":
                var tool = manifest["tools"]![0]!;
                manifest["tools"] = new JsonArray(tool.DeepClone(), tool.DeepClone());
                break;
        }

        await AssertManifestInvalidAsync(manifest, "plugin_manifest_invalid");
    }

    [Theory]
    [InlineData(32_768, true)]
    [InlineData(32_769, false)]
    public async Task ReadAsync_InputSchemaUtf8ByteLimit_IsEnforced(int size, bool valid)
    {
        const string emptySchema = "{\"type\":\"object\",\"description\":\"\"}";
        var padding = new string('a', size - Encoding.UTF8.GetByteCount(emptySchema));
        var schema = $"{{\"type\":\"object\",\"description\":\"{padding}\"}}";
        var manifest = ValidManifest();
        manifest["tools"]![0]!["inputSchema"] = JsonNode.Parse(schema);

        if (valid)
        {
            var loaded = await ReadManifestAsync(manifest);
            Assert.Equal(size, Encoding.UTF8.GetByteCount(loaded.Tools[0].InputSchema.GetRawText()));
        }
        else
        {
            await AssertManifestInvalidAsync(manifest, "plugin_manifest_invalid");
        }
    }

    [Theory]
    [InlineData("{\"type\":42}")]
    [InlineData("{\"type\":\"not-a-type\"}")]
    [InlineData("{\"properties\":[]}")]
    public async Task ReadAsync_InvalidInputSchemaSyntax_ReturnsManifestInvalid(string schema)
    {
        var manifest = ValidManifest();
        manifest["tools"]![0]!["inputSchema"] = JsonNode.Parse(schema);

        await AssertManifestInvalidAsync(manifest, "plugin_manifest_invalid");
    }

    [Theory]
    [InlineData("../outside.dll")]
    [InlineData("nested/../../outside.dll")]
    [InlineData("..\\outside.dll")]
    [InlineData("/outside.dll")]
    [InlineData("C:\\outside.dll")]
    [InlineData("\\\\server\\share\\outside.dll")]
    public async Task ReadAsync_AbsoluteOrTraversalEntryPath_ReturnsSanitizedManifestError(string entryAssembly)
    {
        var manifest = ValidManifest();
        manifest["entryAssembly"] = entryAssembly;

        await AssertManifestInvalidAsync(manifest, "plugin_manifest_invalid");
    }

    [Fact]
    public async Task ReadAsync_EntryPathThroughReparsePoint_ReturnsSanitizedManifestError()
    {
        if (!OperatingSystem.IsWindows()) return;

        var packageDirectory = CreatePackageDirectory();
        var outside = Path.Combine(Path.GetTempPath(), "cf-plugin-outside-" + Guid.NewGuid().ToString("N"));
        var link = Path.Combine(packageDirectory, "link");
        try
        {
            Directory.CreateDirectory(outside);
            await File.WriteAllTextAsync(
                Path.Combine(outside, "Sample.Plugin.dll"),
                "not loaded",
                TestContext.Current.CancellationToken);
            var startInfo = new ProcessStartInfo("cmd", $"/c mklink /J \"{link}\" \"{outside}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            using var process = Process.Start(startInfo)!;
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            if (!Directory.Exists(link)) return;

            var manifest = ValidManifest();
            manifest["entryAssembly"] = "link/Sample.Plugin.dll";
            await WriteManifestAsync(packageDirectory, manifest.ToJsonString());

            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                PluginManifestLoader.ReadAsync(packageDirectory, TestContext.Current.CancellationToken));
            Assert.Equal("plugin_manifest_invalid", error.Message);
            Assert.DoesNotContain(packageDirectory, error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(outside, error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            Cleanup(packageDirectory);
            if (Directory.Exists(outside)) Directory.Delete(outside, recursive: true);
        }
    }

    private static JsonObject ValidManifest() => JsonNode.Parse(
        """
        {
          "id": "sample.cfnote",
          "version": "1.0.0",
          "sdkVersion": 1,
          "entryAssembly": "Sample.Plugin.dll",
          "entryType": "Sample.Plugin.SamplePlugin",
          "fileHandlers": ["cfnote"],
          "nodes": [
            {
              "id": "note",
              "schemaVersion": 1,
              "title": "Note",
              "fields": [
                { "id": "body", "type": "text", "title": "Body", "required": true },
                { "id": "kind", "type": "select", "title": "Kind", "required": false, "options": ["one", "two"] }
              ]
            }
          ],
          "tools": [
            {
              "id": "create_note",
              "description": "Create a note.",
              "readOnly": false,
              "inputSchema": { "type": "object" }
            }
          ]
        }
        """)!.AsObject();

    private static async Task<PluginManifest> ReadManifestAsync(JsonObject manifest) =>
        await ReadRawManifestAsync(manifest.ToJsonString());

    private static async Task<PluginManifest> ReadRawManifestAsync(string content)
    {
        var packageDirectory = CreatePackageDirectory();
        try
        {
            await WriteManifestAsync(packageDirectory, content);
            return await PluginManifestLoader.ReadAsync(
                packageDirectory, TestContext.Current.CancellationToken);
        }
        finally
        {
            Cleanup(packageDirectory);
        }
    }

    private static async Task AssertManifestInvalidAsync(JsonObject manifest, string expectedCode) =>
        await AssertRawManifestInvalidAsync(manifest.ToJsonString(), expectedCode);

    private static async Task AssertRawManifestInvalidAsync(string content, string expectedCode)
    {
        var packageDirectory = CreatePackageDirectory();
        try
        {
            await WriteManifestAsync(packageDirectory, content);
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                PluginManifestLoader.ReadAsync(packageDirectory, TestContext.Current.CancellationToken));
            Assert.Equal(expectedCode, error.Message);
            Assert.DoesNotContain(packageDirectory, error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Cleanup(packageDirectory);
        }
    }

    private static string CreatePackageDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-plugin-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllBytes(Path.Combine(root, "Sample.Plugin.dll"), [0x00, 0x01, 0x02]);
        return root;
    }

    private static async Task WriteManifestAsync(string packageDirectory, string content) =>
        await File.WriteAllTextAsync(
            Path.Combine(packageDirectory, "plugin.json"),
            content,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            TestContext.Current.CancellationToken);

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed class FakePlugin : ICreatorFlowPlugin
    {
        public PluginContributions CreateContributions() => new([], [new FakeTool()]);
    }

    private sealed class FakeTool : IPluginTool
    {
        public string Id => "fake_tool";

        public Task<JsonElement> InvokeAsync(
            JsonElement input,
            IPluginToolContext context,
            CancellationToken ct = default) => Task.FromResult(input);
    }

    private sealed class FakeToolContext : IPluginToolContext
    {
        public IPluginWorkspace Workspace { get; } = new FakeWorkspace();
        public IPluginCanvas Canvas { get; } = new FakeCanvas();
    }

    private sealed class FakeWorkspace : IPluginWorkspace
    {
        public string RootDirectory => string.Empty;
        public Task<Stream> OpenReadAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<string> ReadTextAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task WriteTextAsync(string path, string content, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task CreateDirectoryAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeCanvas : IPluginCanvas
    {
        public Task<string> CreateNodeAsync(
            string nodeId,
            JsonObject properties,
            CancellationToken ct = default) => Task.FromResult("node-1");

        public Task UpdateNodeAsync(
            string canvasNodeId,
            JsonObject properties,
            CancellationToken ct = default) => Task.CompletedTask;
    }
}
