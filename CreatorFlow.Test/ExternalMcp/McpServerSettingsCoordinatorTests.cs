using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test.ExternalMcp;

public sealed class McpServerSettingsCoordinatorTests
{
    private const string ValidToken = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string ToolId = "mcp__alpha__read_item";

    [Fact]
    public void Save_Success_PersistsBothSnapshotsWithOneSettingsSave()
    {
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "settings.json");
            var settings = CreatePersistedSettings(path);
            var serverStore = new McpServerSettingsStore(settings);
            var configurationStore = new McpConfigurationStore(settings);
            var candidateSettings = serverStore.Get();
            candidateSettings.EnabledTools.Add("list_projects");
            var candidateServers = configurationStore.List().ToList();
            candidateServers[0].EnabledTools.Add(ToolId);
            candidateServers[0].ExternalAllowedTools.Add(ToolId);
            candidateServers[0].TrustedReadOnlyTools.Add(ToolId);
            var saveCount = 0;
            var coordinator = new McpServerSettingsCoordinator(
                serverStore,
                configurationStore,
                candidate =>
                {
                    saveCount++;
                    candidate.Save();
                });

            coordinator.Save(candidateSettings, candidateServers);

            Assert.Equal(1, saveCount);
            Assert.Contains("list_projects", serverStore.Get().EnabledTools);
            Assert.Contains(ToolId, configurationStore.List()[0].EnabledTools);
            Assert.Contains(ToolId, configurationStore.List()[0].ExternalAllowedTools);
            Assert.True(IsAllowed(serverStore, configurationStore), "The coordinated grants were not effective after saving.");
            Assert.True(
                File.ReadAllText(path).Contains(ToolId, StringComparison.Ordinal),
                "The external grant was not persisted to settings.json.");
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void Save_InvalidExternalSnapshot_DoesNotPublishGlobalCandidateOrPersist()
    {
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "settings.json");
            var settings = CreatePersistedSettings(path);
            var beforeJson = File.ReadAllText(path);
            var serverStore = new McpServerSettingsStore(settings);
            var configurationStore = new McpConfigurationStore(settings);
            var candidateSettings = serverStore.Get();
            candidateSettings.EnabledTools.Add("list_projects");
            var candidateServers = configurationStore.List().ToList();
            candidateServers.AddRange(configurationStore.List());
            var saveCount = 0;
            var coordinator = new McpServerSettingsCoordinator(
                serverStore,
                configurationStore,
                _ => saveCount++);

            Action apply = () => coordinator.Save(candidateSettings, candidateServers);
            Assert.Throws<ArgumentException>(apply);

            Assert.Equal(0, saveCount);
            Assert.Empty(serverStore.Get().EnabledTools);
            Assert.True(
                string.Equals(beforeJson, File.ReadAllText(path), StringComparison.Ordinal),
                "Validation failure changed settings.json.");
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void Save_PersistenceFailureAfterCandidatePublication_RollsBackBothAndEffectivePolicy()
    {
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "settings.json");
            var settings = CreatePersistedSettings(path);
            var beforeJson = File.ReadAllText(path);
            var serverStore = new McpServerSettingsStore(settings);
            var configurationStore = new McpConfigurationStore(settings);
            Assert.False(IsAllowed(serverStore, configurationStore), "The fixture unexpectedly started with an effective grant.");
            var candidateSettings = serverStore.Get();
            candidateSettings.EnabledTools.Add("list_projects");
            var candidateServers = configurationStore.List().ToList();
            candidateServers[0].EnabledTools.Add(ToolId);
            candidateServers[0].ExternalAllowedTools.Add(ToolId);
            candidateServers[0].TrustedReadOnlyTools.Add(ToolId);
            var saveCount = 0;
            var candidateWasPublishedAndEffective = false;
            var coordinator = new McpServerSettingsCoordinator(
                serverStore,
                configurationStore,
                candidate =>
                {
                    saveCount++;
                    var publishedServer = candidate.McpServers.Single();
                    var publishedProject = candidate.McpServer!.Projects.Single();
                    candidateWasPublishedAndEffective =
                        candidate.McpServer.EnabledTools.Contains("list_projects", StringComparer.Ordinal) &&
                        ExternalMcpToolPolicy.IsAllowed(
                            publishedServer,
                            ToolId,
                            McpExternalExecutionKind.ReadOnly,
                            publishedProject);
                    throw new IOException("Injected settings persistence failure.");
                });

            Action apply = () => coordinator.Save(candidateSettings, candidateServers);
            Assert.Throws<IOException>(apply);

            Assert.Equal(1, saveCount);
            Assert.True(
                candidateWasPublishedAndEffective,
                "Failure injection did not occur after both candidates were published.");
            Assert.Empty(serverStore.Get().EnabledTools);
            Assert.Empty(configurationStore.List()[0].EnabledTools);
            Assert.Empty(configurationStore.List()[0].ExternalAllowedTools);
            Assert.False(IsAllowed(serverStore, configurationStore), "A failed Apply left an effective external grant.");
            Assert.True(
                string.Equals(beforeJson, File.ReadAllText(path), StringComparison.Ordinal),
                "Rollback changed the previously persisted settings.json.");
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static bool IsAllowed(
        McpServerSettingsStore serverStore,
        McpConfigurationStore configurationStore) =>
        ExternalMcpToolPolicy.IsAllowed(
            configurationStore.List().Single(),
            ToolId,
            McpExternalExecutionKind.ReadOnly,
            serverStore.Get().Projects.Single());

    private static AppSettings CreatePersistedSettings(string path)
    {
        var settings = AppSettings.Load(path);
        settings.McpServer = new McpServerSettings
        {
            Enabled = true,
            Token = ValidToken,
            Projects =
            [
                new McpProjectPermission
                {
                    ProjectName = "alpha",
                    Read = true,
                    ExternalMcp = true,
                },
            ],
        };
        settings.McpServers =
        [
            new McpServerDefinition
            {
                Id = "alpha",
                Name = "Alpha",
                Enabled = true,
                Transport = McpTransportType.StreamableHttp,
                Url = "https://example.com/mcp",
            },
        ];
        settings.Save();
        return settings;
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-mcp-coordinator-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
