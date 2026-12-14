using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Mcp;

/// <summary>Mutates global MCP configuration while keeping persisted state and returned snapshots isolated.</summary>
public sealed class McpConfigurationStore
{
    private const int MaximumServers = 16;
    private const int MaximumEnabledTools = 256;
    private readonly AppSettings _settings;
    private readonly object _sync = new();

    internal object SyncRoot => _sync;

    internal AppSettings Settings => _settings;

    /// <summary>Binds the store to application settings. Settings with a path are saved after each mutation.</summary>
    public McpConfigurationStore(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
    }

    /// <summary>Returns a deep-cloned snapshot of all configured servers.</summary>
    public IReadOnlyList<McpServerDefinition> List()
    {
        lock (_sync)
            return Snapshot();
    }

    /// <summary>Returns a deep clone of one server.</summary>
    /// <exception cref="KeyNotFoundException">No server has the supplied id.</exception>
    public McpServerDefinition GetRequired(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        lock (_sync)
        {
            var server = (_settings.McpServers ?? []).FirstOrDefault(candidate =>
                string.Equals(candidate.Id, id, StringComparison.Ordinal));
            return server is null
                ? throw new KeyNotFoundException($"MCP server '{id}' was not found.")
                : Clone(server);
        }
    }

    /// <summary>Validates and saves a new definition or replaces the definition with the same id.</summary>
    /// <remarks>The complete configuration is validated and published as one all-or-nothing mutation.</remarks>
    public void Save(McpServerDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        lock (_sync)
        {
            var candidate = Snapshot();
            var normalized = Clone(definition);
            McpServerValidator.ValidateAndNormalize(normalized);
            var index = FindIndex(candidate, normalized.Id);
            if (index < 0) candidate.Add(normalized);
            else candidate[index] = normalized;
            Commit(candidate);
        }
    }

    /// <summary>Deletes a server if it exists without changing other settings.</summary>
    public void Delete(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        lock (_sync)
        {
            var candidate = Snapshot();
            var index = FindIndex(candidate, id);
            if (index < 0) return;
            candidate.RemoveAt(index);
            Commit(candidate);
        }
    }

    /// <summary>Enables or disables a server while retaining all saved tool preferences.</summary>
    public void SetEnabled(string id, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        lock (_sync)
        {
            var candidate = Snapshot();
            var index = FindRequiredIndex(candidate, id);
            if (candidate[index].Enabled == enabled) return;
            candidate[index].Enabled = enabled;
            Commit(candidate);
        }
    }

    /// <summary>Sets one exact exposed tool id ON or OFF; unspecified tools remain OFF.</summary>
    public void SetToolEnabled(string id, string exposedToolId, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!McpToolNaming.IsValidExposedId(exposedToolId) ||
            !string.Equals(McpToolNaming.TryGetServerId(exposedToolId), id, StringComparison.Ordinal))
            throw new ArgumentException("The exposed MCP tool id is invalid for this server.", nameof(exposedToolId));

        lock (_sync)
        {
            var candidate = Snapshot();
            var index = FindRequiredIndex(candidate, id);
            var tools = candidate[index].EnabledTools ??= [];
            var contains = tools.Contains(exposedToolId, StringComparer.Ordinal);
            if (contains == enabled) return;

            if (enabled) tools.Add(exposedToolId);
            else tools.RemoveAll(tool => string.Equals(tool, exposedToolId, StringComparison.Ordinal));
            Commit(candidate);
        }
    }

    private void Commit(List<McpServerDefinition> candidate)
    {
        var normalized = PrepareCandidate(candidate);
        var original = _settings.McpServers;
        _settings.McpServers = normalized;
        try
        {
            if (!string.IsNullOrEmpty(_settings.SettingsPath)) _settings.Save();
        }
        catch
        {
            _settings.McpServers = original;
            throw;
        }
    }

    internal List<McpServerDefinition> PrepareCandidate(IEnumerable<McpServerDefinition> candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var requested = candidate.ToList();
        if (requested.Count > MaximumServers)
            throw new ArgumentException("CreatorFlow cannot configure more than 16 MCP servers.", nameof(candidate));

        var normalized = requested.Select(Clone).ToList();
        var serverIds = new HashSet<string>(StringComparer.Ordinal);
        var enabledToolCount = 0;
        foreach (var server in normalized)
        {
            if (server is null)
                throw new ArgumentException("MCP server entries cannot be null.", nameof(candidate));
            McpServerValidator.ValidateAndNormalize(server);
            if (!serverIds.Add(server.Id))
                throw new ArgumentException($"MCP server id '{server.Id}' is duplicated.", nameof(candidate));
            enabledToolCount += server.EnabledTools.Count;
        }

        if (enabledToolCount > MaximumEnabledTools)
            throw new ArgumentException("CreatorFlow cannot save more than 256 enabled MCP tool preferences.", nameof(candidate));

        return normalized;
    }

    private List<McpServerDefinition> Snapshot()
    {
        var servers = _settings.McpServers ?? [];
        for (var index = 0; index < servers.Count; index++)
        {
            if (servers[index] is null)
                throw new ArgumentException($"MCP server entry at mcpServers[{index}] cannot be null.", "mcpServers");
        }

        return servers.Select(Clone).ToList();
    }

    private static int FindRequiredIndex(List<McpServerDefinition> servers, string id)
    {
        var index = FindIndex(servers, id);
        return index < 0 ? throw new KeyNotFoundException($"MCP server '{id}' was not found.") : index;
    }

    private static int FindIndex(List<McpServerDefinition> servers, string id) =>
        servers.FindIndex(server => string.Equals(server.Id, id, StringComparison.Ordinal));

    private static McpServerDefinition Clone(McpServerDefinition source) => new()
    {
        Id = source.Id,
        Name = source.Name,
        Enabled = source.Enabled,
        Transport = source.Transport,
        Command = source.Command,
        Arguments = source.Arguments is null ? null : [.. source.Arguments],
        WorkingDirectory = source.WorkingDirectory,
        Environment = source.Environment is null
            ? null
            : new Dictionary<string, string>(source.Environment, source.Environment.Comparer),
        Url = source.Url,
        Headers = source.Headers is null
            ? null
            : new Dictionary<string, string>(source.Headers, source.Headers.Comparer),
        EnabledTools = source.EnabledTools is null ? [] : [.. source.EnabledTools],
        ExternalAllowedTools = source.ExternalAllowedTools is null ? [] : [.. source.ExternalAllowedTools],
        TrustedReadOnlyTools = source.TrustedReadOnlyTools is null ? [] : [.. source.TrustedReadOnlyTools],
        DestructiveAllowedTools = source.DestructiveAllowedTools is null ? [] : [.. source.DestructiveAllowedTools],
        ConnectTimeoutSeconds = source.ConnectTimeoutSeconds,
        CallTimeoutSeconds = source.CallTimeoutSeconds,
    };
}
