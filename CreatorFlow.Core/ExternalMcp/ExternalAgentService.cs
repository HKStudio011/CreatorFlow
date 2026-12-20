using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Skills;
using CreatorFlow.Core.Storyboard;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.ExternalMcp;

/// <summary>Validated inputs for one external parent-agent run.</summary>
/// <param name="Task">Direct user task, bounded before task creation.</param>
/// <param name="Skills">Existing skills explicitly enabled for the project and requested by the caller.</param>
/// <param name="AllowDelegation">Whether the parent may receive the existing delegation built-in.</param>
public sealed record ExternalAgentTaskPayload(
    string Task,
    IReadOnlyList<SkillDefinition> Skills,
    bool AllowDelegation);

/// <summary>Validated inputs for one external delegation run.</summary>
/// <param name="Task">Task assigned to the existing child-agent service.</param>
/// <param name="Purpose">General or storyboard child purpose.</param>
/// <param name="RepairOf">Optional prior delegation whose parent session is reused.</param>
public sealed record ExternalDelegationTaskPayload(
    string Task,
    DelegationPurpose Purpose,
    string? RepairOf);

/// <summary>Signals that a requested skill is unknown or absent from the project's external allowlist.</summary>
public sealed class ExternalSkillNotAllowedException : UnauthorizedAccessException
{
    /// <summary>Creates a sanitized allowlist failure without naming the requested skill.</summary>
    public ExternalSkillNotAllowedException()
        : base("The requested skill is not allowed for this project.")
    {
    }
}

/// <summary>Runs validated external agent and delegation payloads through the existing agent services.</summary>
public sealed class ExternalAgentService
{
    /// <summary>Maximum length of a direct external agent or delegation prompt.</summary>
    public const int MaximumPromptCharacters = 32_000;

    private const int MaximumSelectedSkills = 32;
    private readonly AutomationManager _automationManager;
    private readonly Microsoft.Extensions.AI.IChatClient _chatClient;
    private readonly McpToolGateway? _mcpToolGateway;
    private readonly McpServerSettingsStore? _externalSettings;

    /// <summary>Binds external runs to the shared chat client and canvas notification service.</summary>
    public ExternalAgentService(
        AutomationManager automationManager,
        McpToolGateway? mcpToolGateway = null,
        McpServerSettingsStore? externalSettings = null)
    {
        ArgumentNullException.ThrowIfNull(automationManager);
        _automationManager = automationManager;
        _chatClient = automationManager.ChatClient;
        _mcpToolGateway = mcpToolGateway;
        _externalSettings = externalSettings;
    }

    /// <summary>
    /// Validates a direct prompt and resolves only existing, project-enabled skills before any task is persisted.
    /// </summary>
    public static async Task<ExternalAgentTaskPayload> PrepareAgentAsync(
        IWorkspaceFiles files,
        string task,
        IEnumerable<string>? skillIds,
        IEnumerable<string> enabledSkillIds,
        bool allowDelegation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(enabledSkillIds);
        ValidatePrompt(task);
        var requested = skillIds?.ToArray() ?? [];
        if (requested.Length > MaximumSelectedSkills)
            throw new ArgumentException($"At most {MaximumSelectedSkills} skills may be selected.", nameof(skillIds));
        if (requested.Any(string.IsNullOrWhiteSpace) ||
            requested.Distinct(StringComparer.Ordinal).Count() != requested.Length)
        {
            throw new ArgumentException("Skill ids must be non-empty and distinct.", nameof(skillIds));
        }

        if (requested.Length == 0)
            return new ExternalAgentTaskPayload(task, [], allowDelegation);

        var enabled = enabledSkillIds.ToHashSet(StringComparer.Ordinal);
        var available = (await new SkillLibrary(files).ListAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(skill => skill.Id, StringComparer.Ordinal);
        var selected = new List<SkillDefinition>(requested.Length);
        foreach (var id in requested)
        {
            if (!enabled.Contains(id) || !available.TryGetValue(id, out var skill))
                throw new ExternalSkillNotAllowedException();
            selected.Add(skill);
        }

        return new ExternalAgentTaskPayload(task, selected, allowDelegation);
    }

    /// <summary>Validates and maps a direct delegation request without creating a second delegation path.</summary>
    public static ExternalDelegationTaskPayload PrepareDelegation(
        string task,
        string purpose,
        string? repairOf)
    {
        ValidatePrompt(task);
        var delegationPurpose = purpose switch
        {
            "general" => DelegationPurpose.General,
            "storyboard" => DelegationPurpose.Storyboard,
            _ => throw new ArgumentException("Purpose must be 'storyboard' or 'general'.", nameof(purpose)),
        };
        if (repairOf is not null && string.IsNullOrWhiteSpace(repairOf))
            throw new ArgumentException("Repair delegation id must not be empty.", nameof(repairOf));
        return new ExternalDelegationTaskPayload(task, delegationPurpose, repairOf);
    }

    /// <summary>Dispatches one owned task to the existing parent runtime or delegation service.</summary>
    public Task<ExternalTaskResult> RunAsync(
        ExternalTask task,
        object? payload,
        ExternalTaskExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(context);
        return (task.Type, payload) switch
        {
            (ExternalTaskType.Agent, ExternalAgentTaskPayload agent) =>
                RunAgentAsync(task, agent, context, cancellationToken),
            (ExternalTaskType.Delegation, ExternalDelegationTaskPayload delegation) =>
                RunDelegationAsync(task, delegation, context, cancellationToken),
            _ => throw new ArgumentException("The external task payload does not match its category.", nameof(payload)),
        };
    }

    private async Task<ExternalTaskResult> RunAgentAsync(
        ExternalTask task,
        ExternalAgentTaskPayload payload,
        ExternalTaskExecutionContext context,
        CancellationToken cancellationToken)
    {
        var files = context.Files;
        var sessions = new AgentSessionStore(files);
        var canvasStore = new CanvasStore(files);
        var canvas = await canvasStore.LoadAsync().ConfigureAwait(false);
        var session = new AgentSession
        {
            Title = "External agent",
            EnabledSkillIds = payload.Skills.Select(skill => skill.Id).ToList(),
        };
        var requestedTools = SkillInstructionsBuilder.BuildTools(payload.Skills)
            .Where(tool => !McpToolNaming.IsValidExposedId(tool))
            .Where(tool => payload.AllowDelegation || tool != "delegate_task")
            .ToArray();
        DelegateTools? delegateTools = null;
        if (payload.AllowDelegation && requestedTools.Contains("delegate_task", StringComparer.Ordinal))
        {
            var delegation = new AgentDelegationService(
                files,
                canvas,
                _chatClient,
                sessions,
                new DelegationStore(files),
                new StoryboardStore(files),
                pluginTools: _automationManager.PluginTools);
            delegateTools = new DelegateTools(delegation, session, cancellationToken);
        }

        var builtInTools = AgentTooling.CreateTools(
            new CanvasTools(canvasStore, canvas),
            new WorkspaceTools(files, externalRestrictions: true),
            new MemoryTools(files),
            delegateTools,
            requestedTools);
        var pluginTools = _automationManager.PluginTools?.CreateTools(
            files, canvasStore, canvas, externalRestrictions: true) ?? [];
        var tools = AgentTooling.MergeTools(builtInTools.Concat(pluginTools), []);
        if (_mcpToolGateway is not null && _externalSettings is not null)
        {
            var projectPermission = _externalSettings.Get().Projects.FirstOrDefault(permission =>
                string.Equals(permission.ProjectName, task.ProjectName, StringComparison.OrdinalIgnoreCase))
                ?? new McpProjectPermission { ProjectName = task.ProjectName };
            // Restrict discovery to this run's selected skills; live settings still authorize their grants.
            projectPermission.EnabledSkillIds = payload.Skills.Select(skill => skill.Id).ToList();
            var snapshot = await _mcpToolGateway.CreateExternalSnapshotAsync(
                files, session.Id, projectPermission, cancellationToken).ConfigureAwait(false);
            tools = AgentTooling.MergeTools(builtInTools.Concat(pluginTools), snapshot.Tools);
        }

        var instructions = SkillInstructionsBuilder.BuildInstructions(payload.Skills);
        var runtime = new AgentRuntime(_chatClient, sessions);
        var output = new BoundedAutomationOutput();
        try
        {
            await foreach (var chunk in runtime.SendAsync(
                session, payload.Task, tools, instructions, cancellationToken).ConfigureAwait(false))
            {
                output.Append(chunk);
            }

            return new ExternalTaskResult
            {
                Output = output.ToString(),
                SessionId = session.Id,
            };
        }
        finally
        {
            // Function tools mutate the document in memory; publish only after its durable save succeeds.
            await canvasStore.SaveAsync(canvas).ConfigureAwait(false);
            _automationManager.NotifyCanvasChanged(task.ProjectName);
        }
    }

    private async Task<ExternalTaskResult> RunDelegationAsync(
        ExternalTask task,
        ExternalDelegationTaskPayload payload,
        ExternalTaskExecutionContext context,
        CancellationToken cancellationToken)
    {
        var files = context.Files;
        var sessions = new AgentSessionStore(files);
        var delegations = new DelegationStore(files);
        AgentSession parent;
        if (payload.RepairOf is { } repairOf)
        {
            var previous = await delegations.LoadAsync(repairOf).ConfigureAwait(false);
            parent = await sessions.LoadAsync(previous.ParentSessionId).ConfigureAwait(false);
            var latestParentMessageUtc = parent.Messages
                .LastOrDefault(message => message.Role == AgentMessageRole.User)?.TimestampUtc;
            if (latestParentMessageUtc != previous.ParentMessageUtc)
            {
                throw new InvalidOperationException(
                    "A delegation repair must target the parent session's latest user message.");
            }
        }
        else
        {
            parent = new AgentSession
            {
                Title = "External delegation",
                Messages =
                [
                    new AgentMessage
                    {
                        Role = AgentMessageRole.User,
                        Content = payload.Task,
                    },
                ],
            };
            await sessions.SaveAsync(parent).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var canvas = await new CanvasStore(files).LoadAsync().ConfigureAwait(false);
        var service = new AgentDelegationService(
            files,
            canvas,
            _chatClient,
            sessions,
            delegations,
            new StoryboardStore(files),
            pluginTools: _automationManager.PluginTools);
        var record = await service.DelegateAsync(
            parent, payload.Task, payload.Purpose, payload.RepairOf, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (record.Status != DelegationStatus.Done)
            throw new InvalidOperationException("The delegated task did not complete successfully.");

        return new ExternalTaskResult
        {
            Output = record.Report,
            SessionId = parent.Id,
            DelegationId = record.Id,
        };
    }

    private static void ValidatePrompt(string task)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(task);
        if (task.Length > MaximumPromptCharacters)
        {
            throw new ArgumentException(
                $"Task must not exceed {MaximumPromptCharacters} characters.",
                nameof(task));
        }
    }
}
