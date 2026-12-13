using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.ExternalMcp;

/// <summary>Coordinates external listener settings and MCP tool grants as one validated settings mutation.</summary>
public sealed class McpServerSettingsCoordinator
{
    private readonly McpServerSettingsStore _serverStore;
    private readonly McpConfigurationStore _configurationStore;
    private readonly AppSettings _settings;
    private readonly Action<AppSettings> _persist;

    /// <summary>Binds both stores that share the same application settings instance.</summary>
    public McpServerSettingsCoordinator(
        McpServerSettingsStore serverStore,
        McpConfigurationStore configurationStore)
        : this(serverStore, configurationStore, persist: null)
    {
    }

    internal McpServerSettingsCoordinator(
        McpServerSettingsStore serverStore,
        McpConfigurationStore configurationStore,
        Action<AppSettings>? persist)
    {
        ArgumentNullException.ThrowIfNull(serverStore);
        ArgumentNullException.ThrowIfNull(configurationStore);
        if (!ReferenceEquals(serverStore.Settings, configurationStore.Settings))
            throw new ArgumentException("Both MCP stores must share the same AppSettings instance.", nameof(configurationStore));

        _serverStore = serverStore;
        _configurationStore = configurationStore;
        _settings = serverStore.Settings;
        _persist = persist ?? Persist;
    }

    /// <summary>
    /// Validates both complete snapshots, publishes them under both store locks, and persists them with one save.
    /// Any persistence failure restores both original snapshots before rethrowing.
    /// </summary>
    public void Save(McpServerSettings settings, IReadOnlyList<McpServerDefinition> servers)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(servers);

        // Every coordinated mutation uses this order. Individual store mutations take only their own lock.
        lock (_serverStore.SyncRoot)
        {
            lock (_configurationStore.SyncRoot)
            {
                var serverCandidate = _serverStore.PrepareCandidate(settings);
                var configurationCandidate = _configurationStore.PrepareCandidate(servers);
                var originalSettings = _settings.McpServer;
                var originalServers = _settings.McpServers;
                _settings.McpServer = serverCandidate;
                _settings.McpServers = configurationCandidate;
                try
                {
                    _persist(_settings);
                }
                catch
                {
                    _settings.McpServer = originalSettings;
                    _settings.McpServers = originalServers;
                    throw;
                }
            }
        }
    }

    private static void Persist(AppSettings settings)
    {
        if (!string.IsNullOrEmpty(settings.SettingsPath)) settings.Save();
    }
}
