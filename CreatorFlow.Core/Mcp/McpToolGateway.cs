using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Skills;
using CreatorFlow.Core.Workspace;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace CreatorFlow.Core.Mcp;

/// <summary>Creates deterministic per-run MCP tool snapshots from current global policy and discovery.</summary>
public sealed class McpToolGateway
{
    private const string McpPrefix = "mcp__";
    private readonly McpConfigurationStore _store;
    private readonly McpConnectionManager _connections;
    private readonly McpServerSettingsStore? _externalSettings;

    /// <summary>Binds the gateway to global configuration and the shared connection cache.</summary>
    public McpToolGateway(McpConfigurationStore store, McpConnectionManager connections)
        : this(store, connections, externalSettings: null)
    {
    }

    /// <summary>Binds the gateway to global configuration, shared connections, and live external permissions.</summary>
    public McpToolGateway(
        McpConfigurationStore store,
        McpConnectionManager connections,
        McpServerSettingsStore? externalSettings)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(connections);
        _store = store;
        _connections = connections;
        _externalSettings = externalSettings;
    }

    /// <summary>Creates a snapshot containing every globally enabled and currently discovered MCP tool.</summary>
    public async Task<McpToolSnapshot> CreateInteractiveSnapshotAsync(
        IWorkspaceFiles files,
        string sessionId,
        CancellationToken ct)
    {
        ValidateContext(files, sessionId);
        var tools = new List<AITool>();
        var warnings = new List<string>();
        var excluded = new List<string>();
        var servers = _store.List();
        var displayRedactor = CreateDisplayRedactor(servers);
        foreach (var server in servers.OrderBy(server => server.Id, StringComparer.Ordinal))
        {
            var enabledIds = server.EnabledTools ?? [];
            if (!server.Enabled)
            {
                foreach (var exposedId in enabledIds)
                {
                    excluded.Add(exposedId);
                    warnings.Add($"MCP tool '{exposedId}' was excluded because server '{server.Id}' is disabled.");
                }
                continue;
            }

            if (enabledIds.Count == 0) continue;
            try
            {
                var discovery = await DiscoverAsync(server, ct).ConfigureAwait(false);
                var discoveredIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var descriptor in discovery.Descriptors)
                {
                    discoveredIds.Add(descriptor.ExposedId);
                    if (descriptor.Enabled)
                    {
                        tools.Add(CreatePolicyTool(
                            files,
                            server,
                            discovery.State,
                            discovery.RawByOriginalName[descriptor.OriginalName],
                            descriptor.ExposedId,
                            new McpCallAuditContext(sessionId, AutomationRunId: null)));
                    }
                    else
                    {
                        excluded.Add(descriptor.ExposedId);
                    }
                }

                foreach (var savedId in enabledIds.Where(id => !discoveredIds.Contains(id)))
                {
                    excluded.Add(savedId);
                    warnings.Add($"MCP tool '{savedId}' was excluded because it is no longer available.");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                foreach (var exposedId in enabledIds) excluded.Add(exposedId);
                warnings.Add($"MCP server '{server.Id}' tools were excluded: {RedactError(server, error)}");
            }
        }

        return CreateSnapshot(tools, warnings, excluded, failures: [], displayRedactor);
    }

    /// <summary>Creates a fail-closed snapshot for the MCP identities requested by an automation skill.</summary>
    public async Task<McpToolSnapshot> CreateAutomationSnapshotAsync(
        IWorkspaceFiles files,
        string sessionId,
        string automationRunId,
        IEnumerable<string> requestedToolIds,
        CancellationToken ct)
    {
        ValidateContext(files, sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(automationRunId);
        ArgumentNullException.ThrowIfNull(requestedToolIds);
        var tools = new List<AITool>();
        var excluded = new List<string>();
        var failures = new List<string>();
        var requested = requestedToolIds
            .Where(id => id is not null && id.StartsWith(McpPrefix, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
        foreach (var invalidId in requested.Where(id => !McpToolNaming.IsValidExposedId(id)))
            AddFailure(invalidId, "its exposed identity is invalid", excluded, failures);

        var validRequests = requested.Where(McpToolNaming.IsValidExposedId).ToArray();
        var servers = _store.List();
        var displayRedactor = CreateDisplayRedactor(servers);
        foreach (var group in validRequests.GroupBy(McpToolNaming.TryGetServerId))
        {
            var server = servers.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, group.Key, StringComparison.Ordinal));
            if (server is null)
            {
                foreach (var exposedId in group)
                    AddFailure(exposedId, "its server is deleted or unavailable", excluded, failures);
                continue;
            }

            var candidates = new List<string>();
            foreach (var exposedId in group)
            {
                if (!server.Enabled)
                    AddFailure(exposedId, $"server '{server.Id}' is disabled", excluded, failures);
                else if (!(server.EnabledTools ?? []).Contains(exposedId, StringComparer.Ordinal))
                    AddFailure(exposedId, "it is denied by global tool policy", excluded, failures);
                else
                    candidates.Add(exposedId);
            }

            if (candidates.Count == 0) continue;
            try
            {
                var discovery = await DiscoverAsync(server, ct).ConfigureAwait(false);
                var candidateIds = new HashSet<string>(candidates, StringComparer.Ordinal);
                var resolvedIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var descriptor in discovery.Descriptors)
                {
                    if (!candidateIds.Contains(descriptor.ExposedId) || !descriptor.Enabled) continue;
                    resolvedIds.Add(descriptor.ExposedId);
                    tools.Add(CreatePolicyTool(
                        files,
                        server,
                        discovery.State,
                        discovery.RawByOriginalName[descriptor.OriginalName],
                        descriptor.ExposedId,
                        new McpCallAuditContext(sessionId, automationRunId)));
                }

                foreach (var exposedId in candidates.Where(id => !resolvedIds.Contains(id)))
                    AddFailure(exposedId, "it is no longer discovered by the server", excluded, failures);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                foreach (var exposedId in candidates)
                    AddFailure(exposedId, RedactError(server, error), excluded, failures);
            }
        }

        return CreateSnapshot(
            failures.Count == 0 ? tools : [],
            warnings: [],
            excluded,
            failures,
            displayRedactor);
    }

    /// <summary>Creates a parent-agent snapshot from skill-selected, currently external-allowed tools.</summary>
    public async Task<McpToolSnapshot> CreateExternalSnapshotAsync(
        IWorkspaceFiles files,
        string sessionId,
        McpProjectPermission projectPermission,
        CancellationToken ct)
    {
        ValidateContext(files, sessionId);
        ArgumentNullException.ThrowIfNull(projectPermission);
        if (_externalSettings is null)
            return new McpToolSnapshot([], [], [], []);
        var enabledSkillIds = (projectPermission.EnabledSkillIds ?? []).ToHashSet(StringComparer.Ordinal);
        var selectedSkills = (await new SkillLibrary(files).ListAsync(ct).ConfigureAwait(false))
            .Where(skill => enabledSkillIds.Contains(skill.Id))
            .ToArray();
        var requested = SkillInstructionsBuilder.BuildTools(selectedSkills)
            .Where(McpToolNaming.IsValidExposedId)
            .ToArray();
        var grants = selectedSkills
            .SelectMany(skill => (skill.Tools ?? [])
                .Where(McpToolNaming.IsValidExposedId)
                .Select(tool => (Tool: tool, SkillId: skill.Id)))
            .GroupBy(entry => entry.Tool, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Select(entry => entry.SkillId).ToArray(),
                StringComparer.Ordinal);

        McpProjectPermission? ResolvePermission()
        {
            if (_externalSettings is null) return projectPermission;
            return _externalSettings.Get().Projects.FirstOrDefault(candidate =>
                string.Equals(candidate.ProjectName, projectPermission.ProjectName, StringComparison.OrdinalIgnoreCase));
        }

        return await CreateExternalSnapshotCoreAsync(
            files,
            sessionId,
            projectPermission,
            ResolvePermission,
            requested,
            grants,
            ct).ConfigureAwait(false);
    }

    internal Task<McpToolSnapshot> CreateExternalSnapshotCoreAsync(
        IWorkspaceFiles files,
        string sessionId,
        McpProjectPermission projectPermission,
        Func<McpProjectPermission?> permissionResolver,
        IReadOnlyCollection<string>? requestedToolIds,
        IReadOnlyDictionary<string, string[]>? skillGrants,
        CancellationToken ct)
    {
        ValidateContext(files, sessionId);
        ArgumentNullException.ThrowIfNull(projectPermission);
        ArgumentNullException.ThrowIfNull(permissionResolver);
        return CreateExternalSnapshotCoreImplAsync(
            files, sessionId, projectPermission, permissionResolver, requestedToolIds, skillGrants, ct);
    }

    private async Task<McpToolSnapshot> CreateExternalSnapshotCoreImplAsync(
        IWorkspaceFiles files,
        string sessionId,
        McpProjectPermission projectPermission,
        Func<McpProjectPermission?> permissionResolver,
        IReadOnlyCollection<string>? requestedToolIds,
        IReadOnlyDictionary<string, string[]>? skillGrants,
        CancellationToken ct)
    {
        var tools = new List<AITool>();
        var warnings = new List<string>();
        var excluded = new List<string>();
        var servers = _store.List();
        var displayRedactor = CreateDisplayRedactor(servers);
        var currentPermission = permissionResolver();
        if (!projectPermission.Read || !projectPermission.ExternalMcp ||
            currentPermission is null || !currentPermission.Read || !currentPermission.ExternalMcp ||
            requestedToolIds?.Count == 0)
            return CreateSnapshot(tools, warnings, requestedToolIds ?? [], failures: [], displayRedactor);

        bool HasSkillGrant(McpProjectPermission permission, string exposedId)
        {
            if (skillGrants is null) return true;
            return skillGrants.TryGetValue(exposedId, out var grantingSkills) &&
                grantingSkills.Any((permission.EnabledSkillIds ?? []).Contains);
        }

        foreach (var server in servers.OrderBy(server => server.Id, StringComparer.Ordinal))
        {
            var candidates = (requestedToolIds is null
                    ? (server.ExternalAllowedTools ?? [])
                    : requestedToolIds.Where(id => string.Equals(
                        McpToolNaming.TryGetServerId(id), server.Id, StringComparison.Ordinal)))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (candidates.Length == 0) continue;
            if (!server.Enabled || !HasExternalPreflight(server, candidates, currentPermission))
            {
                excluded.AddRange(candidates);
                continue;
            }

            try
            {
                var discovery = await DiscoverAsync(server, ct).ConfigureAwait(false);
                var resolved = new HashSet<string>(StringComparer.Ordinal);
                foreach (var descriptor in discovery.Descriptors)
                {
                    if (!candidates.Contains(descriptor.ExposedId, StringComparer.Ordinal) || !descriptor.Enabled)
                        continue;
                    var inner = discovery.RawByOriginalName[descriptor.OriginalName];
                    var kind = ExternalMcpToolPolicy.Classify(inner);
                    if (!HasSkillGrant(currentPermission, descriptor.ExposedId) ||
                        !ExternalMcpToolPolicy.IsAllowed(
                            server, descriptor.ExposedId, kind, currentPermission))
                    {
                        excluded.Add(descriptor.ExposedId);
                        continue;
                    }

                    resolved.Add(descriptor.ExposedId);
                    tools.Add(CreateExternalPolicyTool(
                        files,
                        server,
                        discovery.State,
                        inner,
                        descriptor.ExposedId,
                        kind,
                        permissionResolver,
                        HasSkillGrant,
                        new McpCallAuditContext(sessionId, AutomationRunId: null)));
                }

                excluded.AddRange(candidates.Where(id => !resolved.Contains(id) &&
                    !tools.Any(tool => tool.Name == id)));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (ArgumentException)
            {
                throw new ExternalMcpToolValidationException();
            }
            catch (Exception error)
            {
                excluded.AddRange(candidates);
                warnings.Add($"MCP server '{server.Id}' external tools were excluded: {RedactError(server, error)}");
            }
        }

        return CreateSnapshot(tools, warnings, excluded, failures: [], displayRedactor);
    }

    private static bool HasExternalPreflight(
        McpServerDefinition server,
        IEnumerable<string> candidates,
        McpProjectPermission permission) =>
        candidates.Any(id =>
            (server.EnabledTools ?? []).Contains(id, StringComparer.Ordinal) &&
            (server.ExternalAllowedTools ?? []).Contains(id, StringComparer.Ordinal) &&
            ((server.TrustedReadOnlyTools ?? []).Contains(id, StringComparer.Ordinal) ||
             (server.DestructiveAllowedTools ?? []).Contains(id, StringComparer.Ordinal))) &&
        permission.Read && permission.ExternalMcp;

    private McpPolicyTool CreateExternalPolicyTool(
        IWorkspaceFiles files,
        McpServerDefinition server,
        ConnectionState state,
        McpClientTool inner,
        string exposedId,
        McpExternalExecutionKind kind,
        Func<McpProjectPermission?> permissionResolver,
        Func<McpProjectPermission, string, bool> hasSkillGrant,
        McpCallAuditContext context)
    {
        var snapshotSecrets = ConfiguredSecrets(server);
        McpCallAuditStore CreateAuditStore()
        {
            try
            {
                var current = _store.GetRequired(server.Id);
                return new McpCallAuditStore(
                    files, snapshotSecrets.Concat(ConfiguredSecrets(current)));
            }
            catch (KeyNotFoundException)
            {
                return new McpCallAuditStore(files, snapshotSecrets);
            }
        }

        return new McpPolicyTool(
            inner,
            exposedId,
            () =>
            {
                if (!_connections.IsInvocationAllowed(state, exposedId)) return false;
                McpServerDefinition current;
                try
                {
                    current = _store.GetRequired(server.Id);
                }
                catch (KeyNotFoundException)
                {
                    return false;
                }

                var permission = permissionResolver();
                return permission is not null && hasSkillGrant(permission, exposedId) &&
                    ExternalMcpToolPolicy.IsAllowed(current, exposedId, kind, permission);
            },
            TimeSpan.FromSeconds(Math.Min(server.CallTimeoutSeconds, 60)),
            new McpCallAuditStore(files, snapshotSecrets),
            context,
            sanitizeErrorCategory: true,
            useDedicatedPolicyException: true,
            auditStoreFactory: CreateAuditStore);
    }

    private async Task<ServerDiscovery> DiscoverAsync(McpServerDefinition server, CancellationToken ct)
    {
        var connection = await _connections.ListToolsForPolicyAsync(server, ct).ConfigureAwait(false);
        var descriptors = McpConnectionManager.CreateDescriptors(server, connection.Tools);
        return new ServerDiscovery(
            connection.State,
            descriptors,
            connection.Tools.ToDictionary(tool => tool.ProtocolTool.Name, StringComparer.Ordinal));
    }

    private McpPolicyTool CreatePolicyTool(
        IWorkspaceFiles files,
        McpServerDefinition server,
        ConnectionState state,
        McpClientTool inner,
        string exposedId,
        McpCallAuditContext context) =>
        new(
            inner,
            exposedId,
            () => _connections.IsInvocationAllowed(state, exposedId),
            TimeSpan.FromSeconds(server.CallTimeoutSeconds),
            new McpCallAuditStore(files, ConfiguredSecrets(server)),
            context);

    private static McpToolSnapshot CreateSnapshot(
        IEnumerable<AITool> tools,
        IEnumerable<string> warnings,
        IEnumerable<string> excluded,
        IEnumerable<string> failures,
        McpRedactor displayRedactor)
    {
        string Safe(string value) => displayRedactor.RedactAndCap(value) ?? "";
        return new(
            tools.OrderBy(tool => tool.Name, StringComparer.Ordinal).ToArray(),
            Sorted(warnings.Select(Safe)),
            Sorted(excluded.Select(Safe)),
            Sorted(failures.Select(Safe)));
    }

    internal McpRedactor CreateRedactor() => new McpRedactorFactory(_store).Create();

    private static McpRedactor CreateDisplayRedactor(IEnumerable<McpServerDefinition> servers) =>
        new(servers.SelectMany(ConfiguredSecrets));

    private static string[] Sorted(IEnumerable<string> values) => values
        .Distinct(StringComparer.Ordinal)
        .OrderBy(value => value, StringComparer.Ordinal)
        .ToArray();

    private static void AddFailure(
        string exposedId,
        string reason,
        ICollection<string> excluded,
        ICollection<string> failures)
    {
        excluded.Add(exposedId);
        failures.Add($"Required MCP tool '{exposedId}' is unavailable because {reason}.");
    }

    private static string RedactError(McpServerDefinition server, Exception error) =>
        new McpRedactor(ConfiguredSecrets(server)).RedactAndCap(error.Message) ?? "Unknown MCP discovery error.";

    private static string[] ConfiguredSecrets(McpServerDefinition server)
    {
        IEnumerable<string> secrets = [];
        if (server.Environment is not null) secrets = secrets.Concat(server.Environment.Values);
        if (server.Headers is not null) secrets = secrets.Concat(server.Headers.Values);
        return secrets.Where(value => !string.IsNullOrEmpty(value)).Distinct(StringComparer.Ordinal).ToArray();
    }

    private static void ValidateContext(IWorkspaceFiles files, string sessionId)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
    }

    private sealed record ServerDiscovery(
        ConnectionState State,
        IReadOnlyList<McpToolDescriptor> Descriptors,
        IReadOnlyDictionary<string, McpClientTool> RawByOriginalName);
}
