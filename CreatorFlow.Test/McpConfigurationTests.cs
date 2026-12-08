using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class McpConfigurationTests
{
    private static (AppSettings Settings, McpConfigurationStore Store, string Path, string Root) CreateStore()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-mcp-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "settings.json");
        var settings = AppSettings.Load(path);
        return (settings, new McpConfigurationStore(settings), path, root);
    }

    private static McpServerDefinition Stdio(string id = "local") => new()
    {
        Id = id,
        Name = "Local tools",
        Transport = McpTransportType.Stdio,
        Command = "dotnet",
        Arguments = ["server.dll"],
    };

    private static McpServerDefinition Http(string id = "remote", string url = "https://example.com/mcp") => new()
    {
        Id = id,
        Name = "Remote tools",
        Transport = McpTransportType.StreamableHttp,
        Url = url,
    };

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [Theory]
    [InlineData("{ \"llmModel\": \"legacy-model\" }")]
    [InlineData("{ \"llmModel\": \"legacy-model\", \"mcpServers\": null }")]
    public void Load_LegacySettingsWithoutServerList_ReturnsEmptyMcpServers(string json)
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-mcp-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "settings.json");
        try
        {
            File.WriteAllText(path, json);

            var settings = AppSettings.Load(path);

            Assert.Equal("legacy-model", settings.LlmModel);
            Assert.NotNull(settings.McpServers);
            Assert.Empty(settings.McpServers);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Definition_Defaults_AreSafeAndBounded()
    {
        var definition = new McpServerDefinition();

        Assert.False(definition.Enabled);
        Assert.Equal(15, definition.ConnectTimeoutSeconds);
        Assert.Equal(60, definition.CallTimeoutSeconds);
        Assert.Empty(definition.EnabledTools);
    }

    [Fact]
    public void ValidateAndNormalize_Stdio_TrimsScalarConfiguration()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-mcp-working-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var definition = Stdio(" local ");
            definition.Name = "  Local tools  ";
            definition.Command = "  dotnet  ";
            definition.WorkingDirectory = $"  {root}  ";
            definition.Arguments = ["  --flag  ", "value with spaces"];
            definition.Environment = new() { ["DUMMY_KEY"] = " value with spaces " };

            var normalized = McpServerValidator.ValidateAndNormalize(definition);

            Assert.Same(definition, normalized);
            Assert.Equal("local", definition.Id);
            Assert.Equal("Local tools", definition.Name);
            Assert.Equal("dotnet", definition.Command);
            Assert.Equal(root, definition.WorkingDirectory);
            Assert.Equal(["  --flag  ", "value with spaces"], definition.Arguments);
            Assert.Equal(" value with spaces ", definition.Environment["DUMMY_KEY"]);
        }
        finally { Cleanup(root); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("Local")]
    [InlineData("local_id")]
    [InlineData("local/id")]
    [InlineData("abcdefghijklmnopqrstuvwxyzabcdefg")]
    public void ValidateAndNormalize_InvalidServerId_Throws(string? id)
    {
        var definition = Stdio();
        definition.Id = id!;

        Assert.Throws<ArgumentException>(() => McpServerValidator.ValidateAndNormalize(definition));
    }

    [Fact]
    public void ValidateAndNormalize_BlankDisplayName_Throws()
    {
        var definition = Stdio();
        definition.Name = "  ";

        Assert.Throws<ArgumentException>(() => McpServerValidator.ValidateAndNormalize(definition));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void ValidateAndNormalize_StdioRequiresCommand(string? command)
    {
        var definition = Stdio();
        definition.Command = command;

        Assert.Throws<ArgumentException>(() => McpServerValidator.ValidateAndNormalize(definition));
    }

    [Fact]
    public void ValidateAndNormalize_StdioRejectsHttpOnlyFields()
    {
        var withUrl = Stdio();
        withUrl.Url = "https://example.com/mcp";
        var withHeaders = Stdio();
        withHeaders.Headers = new();

        Assert.Throws<ArgumentException>(() => McpServerValidator.ValidateAndNormalize(withUrl));
        Assert.Throws<ArgumentException>(() => McpServerValidator.ValidateAndNormalize(withHeaders));
    }

    [Fact]
    public void ValidateAndNormalize_HttpRejectsStdioOnlyFields()
    {
        var withCommand = Http();
        withCommand.Command = "dotnet";
        var withArguments = Http();
        withArguments.Arguments = [];
        var withWorkingDirectory = Http();
        withWorkingDirectory.WorkingDirectory = Path.GetTempPath();
        var withEnvironment = Http();
        withEnvironment.Environment = new();

        Assert.Throws<ArgumentException>(() => McpServerValidator.ValidateAndNormalize(withCommand));
        Assert.Throws<ArgumentException>(() => McpServerValidator.ValidateAndNormalize(withArguments));
        Assert.Throws<ArgumentException>(() => McpServerValidator.ValidateAndNormalize(withWorkingDirectory));
        Assert.Throws<ArgumentException>(() => McpServerValidator.ValidateAndNormalize(withEnvironment));
    }

    [Fact]
    public void ValidateAndNormalize_InvalidWorkingDirectory_Throws()
    {
        var relative = Stdio();
        relative.WorkingDirectory = "relative/path";
        var missing = Stdio();
        missing.WorkingDirectory = Path.Combine(Path.GetTempPath(), "cf-missing-" + Guid.NewGuid().ToString("N"));

        Assert.Throws<ArgumentException>(() => McpServerValidator.ValidateAndNormalize(relative));
        Assert.Throws<ArgumentException>(() => McpServerValidator.ValidateAndNormalize(missing));
    }

    [Theory]
    [InlineData("https://example.com/mcp")]
    [InlineData("http://localhost:5000/mcp")]
    [InlineData("http://127.0.0.1:5000/mcp")]
    [InlineData("http://[::1]:5000/mcp")]
    public void ValidateAndNormalize_AllowsHttpsAndLoopbackHttp(string url)
    {
        var definition = Http(url: url);

        McpServerValidator.ValidateAndNormalize(definition);

        Assert.Equal(url, definition.Url);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-url")]
    [InlineData("ftp://example.com/mcp")]
    [InlineData("http://example.com/mcp")]
    [InlineData("http://localhost.evil.example/mcp")]
    public void ValidateAndNormalize_InvalidOrRemotePlainHttpUrl_Throws(string? url)
    {
        var definition = Http();
        definition.Url = url;

        Assert.Throws<ArgumentException>(() => McpServerValidator.ValidateAndNormalize(definition));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(301)]
    public void ValidateAndNormalize_ConnectTimeoutOutsideBounds_Throws(int seconds)
    {
        var definition = Stdio();
        definition.ConnectTimeoutSeconds = seconds;

        Assert.Throws<ArgumentException>(() => McpServerValidator.ValidateAndNormalize(definition));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(3601)]
    public void ValidateAndNormalize_CallTimeoutOutsideBounds_Throws(int seconds)
    {
        var definition = Stdio();
        definition.CallTimeoutSeconds = seconds;

        Assert.Throws<ArgumentException>(() => McpServerValidator.ValidateAndNormalize(definition));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(300)]
    public void ValidateAndNormalize_ConnectTimeoutBounds_AreAccepted(int seconds)
    {
        var definition = Stdio();
        definition.ConnectTimeoutSeconds = seconds;

        McpServerValidator.ValidateAndNormalize(definition);

        Assert.Equal(seconds, definition.ConnectTimeoutSeconds);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3600)]
    public void ValidateAndNormalize_CallTimeoutBounds_AreAccepted(int seconds)
    {
        var definition = Stdio();
        definition.CallTimeoutSeconds = seconds;

        McpServerValidator.ValidateAndNormalize(definition);

        Assert.Equal(seconds, definition.CallTimeoutSeconds);
    }

    [Fact]
    public void ToolNaming_Create_UsesExactNamespacedIdentity()
    {
        Assert.Equal("mcp__local-1__get_weather-2", McpToolNaming.Create("local-1", "get_weather-2"));
        Assert.Equal("mcp__local__Tool", McpToolNaming.Create("local", "Tool"));
        Assert.NotEqual(
            McpToolNaming.Create("first", "echo"),
            McpToolNaming.Create("second", "echo"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("bad id")]
    [InlineData("bad.id")]
    [InlineData("bad/id")]
    [InlineData("bad:id")]
    [InlineData("công cụ")]
    public void ToolNaming_InvalidOriginalName_Throws(string? originalName)
    {
        Assert.Throws<ArgumentException>(() => McpToolNaming.Create("local", originalName!));
    }

    [Fact]
    public void ToolNaming_OverlongExposedId_ThrowsAndIsInvalid()
    {
        var originalName = new string('a', 121);
        var exposedId = "mcp__local__" + originalName;

        Assert.Throws<ArgumentException>(() => McpToolNaming.Create("local", originalName));
        Assert.False(McpToolNaming.IsValidExposedId(exposedId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("mcp__local__")]
    [InlineData("mcp__Local__echo")]
    [InlineData("mcp__local__bad.name")]
    [InlineData("other__local__echo")]
    [InlineData("mcp__local_echo")]
    public void ToolNaming_InvalidExposedIds_AreRejected(string? exposedId)
    {
        Assert.False(McpToolNaming.IsValidExposedId(exposedId));
        Assert.Null(McpToolNaming.TryGetServerId(exposedId));
    }

    [Fact]
    public void ToolNaming_ValidExposedId_RoundtripsServerId()
    {
        const string exposedId = "mcp__local-1__nested__tool_name";

        Assert.True(McpToolNaming.IsValidExposedId(exposedId));
        Assert.Equal("local-1", McpToolNaming.TryGetServerId(exposedId));
    }

    [Fact]
    public void Save_DeepClonesInputAndOutputSnapshots()
    {
        var (settings, store, path, root) = CreateStore();
        try
        {
            var definition = Stdio();
            definition.Environment = new() { ["DUMMY_KEY"] = "original" };
            definition.EnabledTools = ["mcp__local__echo"];
            store.Save(definition);

            definition.Name = "mutated input";
            definition.Arguments![0] = "mutated.dll";
            definition.Environment["DUMMY_KEY"] = "mutated";
            definition.EnabledTools[0] = "mcp__local__mutated";

            var snapshot = store.GetRequired("local");
            Assert.Equal("Local tools", snapshot.Name);
            Assert.Equal("server.dll", snapshot.Arguments![0]);
            Assert.Equal("original", snapshot.Environment!["DUMMY_KEY"]);
            Assert.Equal("mcp__local__echo", snapshot.EnabledTools[0]);

            snapshot.Name = "mutated output";
            snapshot.Arguments[0] = "output.dll";
            snapshot.Environment["DUMMY_KEY"] = "output";
            snapshot.EnabledTools.Clear();
            var listed = store.List();
            listed[0].Arguments![0] = "listed.dll";

            Assert.Equal("server.dll", store.GetRequired("local").Arguments![0]);
            Assert.Equal("original", store.GetRequired("local").Environment!["DUMMY_KEY"]);
            Assert.Equal("mcp__local__echo", store.GetRequired("local").EnabledTools[0]);
            Assert.Equal("server.dll", AppSettings.Load(path).McpServers[0].Arguments![0]);
            Assert.Single(settings.McpServers);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Save_ExistingId_ReplacesDefinitionWithoutDuplicating()
    {
        var (_, store, _, root) = CreateStore();
        try
        {
            store.Save(Stdio());
            var replacement = Stdio();
            replacement.Name = "Replacement";

            store.Save(replacement);

            Assert.Single(store.List());
            Assert.Equal("Replacement", store.GetRequired("local").Name);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Save_DuplicatePersistedIds_FailsWithoutPublishingChanges()
    {
        var (settings, store, path, root) = CreateStore();
        try
        {
            store.Save(Stdio());
            var before = File.ReadAllText(path);
            settings.McpServers.Add(Stdio());

            Assert.Throws<ArgumentException>(() => store.Save(Http("other")));

            Assert.Equal(before, File.ReadAllText(path));
            Assert.DoesNotContain(settings.McpServers, server => server.Id == "other");
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Save_MoreThanSixteenServers_FailsWithoutPublishingChanges()
    {
        var (settings, store, path, root) = CreateStore();
        try
        {
            for (var index = 0; index < 16; index++)
                store.Save(Stdio($"server-{index}"));
            var before = File.ReadAllText(path);

            Assert.Throws<ArgumentException>(() => store.Save(Stdio("server-16")));

            Assert.Equal(16, settings.McpServers.Count);
            Assert.Equal(before, File.ReadAllText(path));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Save_MoreThan128EnabledToolsForServer_FailsWithoutPublishingChanges()
    {
        var (settings, store, path, root) = CreateStore();
        try
        {
            store.Save(Stdio());
            var before = File.ReadAllText(path);
            var definition = Stdio();
            definition.EnabledTools = Enumerable.Range(0, 129)
                .Select(index => $"mcp__local__tool{index}")
                .ToList();

            Assert.Throws<ArgumentException>(() => store.Save(definition));

            Assert.Empty(settings.McpServers[0].EnabledTools);
            Assert.Equal(before, File.ReadAllText(path));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Save_MoreThan256EnabledToolsAcrossApp_FailsEvenWhenServersAreOff()
    {
        var (settings, store, path, root) = CreateStore();
        try
        {
            foreach (var id in new[] { "first", "second" })
            {
                var definition = Stdio(id);
                definition.EnabledTools = Enumerable.Range(0, 128)
                    .Select(index => $"mcp__{id}__tool{index}")
                    .ToList();
                store.Save(definition);
            }
            var before = File.ReadAllText(path);
            var extra = Stdio("third");
            extra.EnabledTools = ["mcp__third__tool0"];

            Assert.Throws<ArgumentException>(() => store.Save(extra));

            Assert.Equal(2, settings.McpServers.Count);
            Assert.Equal(256, settings.McpServers.Sum(server => server.EnabledTools.Count));
            Assert.Equal(before, File.ReadAllText(path));
        }
        finally { Cleanup(root); }
    }

    [Theory]
    [InlineData("mcp__other__echo")]
    [InlineData("mcp__local__bad.name")]
    [InlineData("not-mcp")]
    public void Save_EnabledToolWithWrongOrInvalidIdentity_Throws(string exposedId)
    {
        var (_, store, _, root) = CreateStore();
        try
        {
            var definition = Stdio();
            definition.EnabledTools = [exposedId];

            Assert.Throws<ArgumentException>(() => store.Save(definition));
            Assert.Empty(store.List());
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Save_DuplicateEnabledToolIds_ThrowsButCaseDistinctNamesRemainDistinct()
    {
        var (_, store, _, root) = CreateStore();
        try
        {
            var duplicate = Stdio();
            duplicate.EnabledTools = ["mcp__local__echo", "mcp__local__echo"];
            Assert.Throws<ArgumentException>(() => store.Save(duplicate));

            var caseDistinct = Stdio();
            caseDistinct.EnabledTools = ["mcp__local__echo", "mcp__local__Echo"];
            store.Save(caseDistinct);

            Assert.Equal(2, store.GetRequired("local").EnabledTools.Count);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void ServerAndToolToggles_PreservePreferencesAndLeaveNewToolsOff()
    {
        var (_, store, _, root) = CreateStore();
        try
        {
            var definition = Stdio();
            definition.Enabled = true;
            definition.EnabledTools = ["mcp__local__echo"];
            store.Save(definition);

            store.SetEnabled("local", false);

            var disabled = store.GetRequired("local");
            Assert.False(disabled.Enabled);
            Assert.Equal("mcp__local__echo", Assert.Single(disabled.EnabledTools));

            store.SetToolEnabled("local", "mcp__local__another", true);

            var stillDisabled = store.GetRequired("local");
            Assert.False(stillDisabled.Enabled);
            Assert.Contains("mcp__local__echo", stillDisabled.EnabledTools);
            Assert.Contains("mcp__local__another", stillDisabled.EnabledTools);
            Assert.DoesNotContain("mcp__local__new_tool", stillDisabled.EnabledTools);

            store.SetToolEnabled("local", "mcp__local__echo", false);
            store.SetEnabled("local", true);

            var reenabled = store.GetRequired("local");
            Assert.True(reenabled.Enabled);
            Assert.Equal("mcp__local__another", Assert.Single(reenabled.EnabledTools));
            Assert.DoesNotContain("mcp__local__echo", reenabled.EnabledTools);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void SetToolEnabled_WrongServerIdentity_FailsWithoutChangingPreferences()
    {
        var (_, store, _, root) = CreateStore();
        try
        {
            var definition = Stdio();
            definition.EnabledTools = ["mcp__local__echo"];
            store.Save(definition);

            Assert.Throws<ArgumentException>(() =>
                store.SetToolEnabled("local", "mcp__other__echo", true));

            Assert.Equal("mcp__local__echo", Assert.Single(store.GetRequired("local").EnabledTools));
        }
        finally { Cleanup(root); }
    }

    [Theory]
    [InlineData("list")]
    [InlineData("save")]
    [InlineData("delete")]
    [InlineData("set-enabled")]
    [InlineData("set-tool-enabled")]
    public void NullPersistedServerEntry_ThrowsIndexedArgumentExceptionBeforeCloning(string operation)
    {
        var settings = new AppSettings
        {
            McpServers = [Stdio("first"), null!, Stdio("third")],
        };
        var store = new McpConfigurationStore(settings);

        var error = Assert.Throws<ArgumentException>(() =>
        {
            switch (operation)
            {
                case "list":
                    store.List();
                    break;
                case "save":
                    store.Save(Stdio("new"));
                    break;
                case "delete":
                    store.Delete("first");
                    break;
                case "set-enabled":
                    store.SetEnabled("first", true);
                    break;
                case "set-tool-enabled":
                    store.SetToolEnabled("first", "mcp__first__echo", true);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(operation));
            }
        });

        Assert.Contains("mcpServers[1]", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, settings.McpServers.Count);
        Assert.Null(settings.McpServers[1]);
    }

    [Fact]
    public void Delete_RemovesDefinitionAndPersistsRemainingSettings()
    {
        var (_, store, path, root) = CreateStore();
        try
        {
            store.Save(Stdio());

            store.Delete("local");

            Assert.Empty(store.List());
            var loaded = AppSettings.Load(path);
            Assert.Empty(loaded.McpServers);
            Assert.Equal("http://localhost:1234/v1", loaded.LlmBaseUrl);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void HttpSettings_RoundtripTransportAndHeaders()
    {
        var (_, store, path, root) = CreateStore();
        try
        {
            var definition = Http();
            definition.Headers = new() { ["Authorization"] = "Bearer dummy-secret" };
            store.Save(definition);

            var loaded = AppSettings.Load(path).McpServers[0];

            Assert.Equal(McpTransportType.StreamableHttp, loaded.Transport);
            Assert.Equal("https://example.com/mcp", loaded.Url);
            Assert.Equal("Bearer dummy-secret", loaded.Headers!["Authorization"]);
            Assert.Null(loaded.Command);
            Assert.Null(loaded.Arguments);
        }
        finally { Cleanup(root); }
    }
}
