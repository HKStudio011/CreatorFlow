using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Timeline;
using CreatorFlow.Core.Workspace;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Server;

namespace CreatorFlow.McpServer;

/// <summary>External MCP tools guarded by live server, tool, project permissions, and the shared mutation lease.</summary>
[McpServerToolType]
public sealed class ExternalMcpTools
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
    private readonly McpServerSettingsStore _settingsStore;
    private readonly ProjectStore _projects;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ExternalWriteService _writeService;
    private readonly ExternalMediaService _mediaService;
    private readonly ExternalTimelineService _timelineService;
    private readonly ExternalTaskManager? _taskManager;
    private readonly ExternalMcpToolService? _externalToolService;
    private readonly ExternalPluginToolService? _pluginToolService;
    private readonly AppSettings? _appSettings;

    /// <summary>Creates tools backed by shared project, automation, task, and authenticated HTTP services.</summary>
    public ExternalMcpTools(
        McpServerSettingsStore settingsStore,
        ProjectStore projects,
        IHttpContextAccessor httpContextAccessor,
        AutomationManager automationManager,
        ExternalTaskManager? taskManager = null,
        ExternalMediaService? mediaService = null,
        ExternalTimelineService? timelineService = null,
        ExternalMcpToolService? externalToolService = null,
        AppSettings? appSettings = null,
        ExternalPluginToolService? pluginToolService = null)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(httpContextAccessor);
        ArgumentNullException.ThrowIfNull(automationManager);
        _settingsStore = settingsStore;
        _projects = projects;
        _httpContextAccessor = httpContextAccessor;
        _writeService = new ExternalWriteService(automationManager);
        _mediaService = mediaService ?? new ExternalMediaService(new AppSettings());
        _timelineService = timelineService ?? new ExternalTimelineService(new AppSettings(), automationManager);
        _taskManager = taskManager;
        _externalToolService = externalToolService;
        _appSettings = appSettings;
        _pluginToolService = pluginToolService;
    }

    /// <summary>Lists only existing projects explicitly granted read permission.</summary>
    [McpServerTool(Name = "list_projects", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists only projects for which external MCP read permission is explicitly enabled.")]
    public async Task<string> ListProjectsAsync(CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "list_projects",
            projectName: null,
            projectScoped: false,
            new { },
            (_, settings, _) =>
            {
                var readable = settings.Projects
                    .Where(permission => permission.Read)
                    .Select(permission => permission.ProjectName)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var projects = _projects.ListProjects()
                    .Where(project => readable.Contains(project.Name))
                    .Select(project => new { name = project.Name });
                return Task.FromResult<string?>(JsonSerializer.Serialize(new { projects }, JsonOptions));
            },
            cancellationToken).ConfigureAwait(false) ?? "";

    /// <summary>Returns the saved canvas nodes and edges for a readable project.</summary>
    [McpServerTool(Name = "get_canvas_summary", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Returns saved canvas nodes (id, type, position, text/asset) and edges for a readable project.")]
    public async Task<string> GetCanvasSummaryAsync(
        [Description("Exact project name")] string projectName,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "get_canvas_summary",
            projectName,
            projectScoped: true,
            new { projectName },
            async (files, _, _) =>
            {
                var store = new CanvasStore(files!);
                var document = await store.LoadAsync().ConfigureAwait(false);
                return new CanvasTools(store, document).GetCanvasSummary();
            },
            cancellationToken).ConfigureAwait(false) ?? "";

    /// <summary>Reads a UTF-8 text file through the project's no-escape and no-reparse workspace guards.</summary>
    [McpServerTool(Name = "read_workspace_file", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Reads a text file inside a readable project; rooted paths, escapes, and reparse points are rejected.")]
    public async Task<string> ReadWorkspaceFileAsync(
        [Description("Exact project name")] string projectName,
        [Description("Project-relative text file path")] string path,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "read_workspace_file",
            projectName,
            projectScoped: true,
            new { projectName, path },
            async (files, _, _) => await ExternalWorkspaceFilePolicy.ReadBoundedTextAsync(files!, path, cancellationToken)
                .ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false) ?? "";

    /// <summary>Recalls one value from the project's long-term memory.</summary>
    [McpServerTool(Name = "recall", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Recalls a value from the readable project's memory.json; returns no content when the key is absent.")]
    public Task<string?> RecallAsync(
        [Description("Exact project name")] string projectName,
        [Description("Memory key to read")] string key,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(
            "recall",
            projectName,
            projectScoped: true,
            new { projectName, key },
            (files, _, _) =>
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(key);
                return new MemoryTools(files!).Recall(key);
            },
            cancellationToken);

    /// <summary>Returns the saved timeline document for a readable project.</summary>
    [McpServerTool(Name = "get_timeline", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Returns the readable project's saved timeline.json document.")]
    public async Task<string> GetTimelineAsync(
        [Description("Exact project name")] string projectName,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "get_timeline",
            projectName,
            projectScoped: true,
            new { projectName },
            async (files, _, _) =>
            {
                try
                {
                    var document = await new TimelineStore(files!).LoadAsync().ConfigureAwait(false);
                    return JsonSerializer.Serialize(document, JsonOptions);
                }
                catch (JsonException)
                {
                    throw McpToolError.Validation("invalid_timeline");
                }
            },
            cancellationToken).ConfigureAwait(false) ?? "";

    /// <summary>Creates a text node in a writable project and notifies its open canvas.</summary>
    [McpServerTool(Name = "create_text_node", ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Creates a text node in a project with explicit read and write permissions.")]
    public async Task<string> CreateTextNodeAsync(
        [Description("Exact project name")] string projectName,
        [Description("Text content of the node")] string content,
        [Description("X position on the canvas (default 80)")] double x = 80,
        [Description("Y position on the canvas (default 80)")] double y = 80,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "create_text_node",
            projectName,
            projectScoped: true,
            new { projectName, content, x, y },
            async (files, _, canonicalProjectName) => await _writeService.CreateTextNodeAsync(
                canonicalProjectName!, files!, content, x, y, cancellationToken).ConfigureAwait(false),
            cancellationToken,
            requireWrite: true).ConfigureAwait(false) ?? "";

    /// <summary>Updates a text node in a writable project and notifies its open canvas.</summary>
    [McpServerTool(Name = "update_text_node", ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Updates a text node in a project with explicit read and write permissions.")]
    public async Task<string> UpdateTextNodeAsync(
        [Description("Exact project name")] string projectName,
        [Description("Id of the text node to update")] string id,
        [Description("New text content")] string content,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "update_text_node",
            projectName,
            projectScoped: true,
            new { projectName, id, content },
            async (files, _, canonicalProjectName) => await _writeService.UpdateTextNodeAsync(
                canonicalProjectName!, files!, id, content, cancellationToken).ConfigureAwait(false),
            cancellationToken,
            requireWrite: true).ConfigureAwait(false) ?? "";

    /// <summary>Writes a UTF-8 file in a writable project, exclusively unless overwrite is explicit.</summary>
    [McpServerTool(Name = "write_workspace_file", ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Writes a text file inside a project with explicit read and write permissions; existing files require overwrite=true.")]
    public async Task<string> WriteWorkspaceFileAsync(
        [Description("Exact project name")] string projectName,
        [Description("Project-relative text file path")] string path,
        [Description("UTF-8 text content")] string content,
        [Description("Explicitly allow replacing an existing file")] bool overwrite = false,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "write_workspace_file",
            projectName,
            projectScoped: true,
            new { projectName, path, content, overwrite },
            async (files, _, canonicalProjectName) => await _writeService.WriteWorkspaceFileAsync(
                canonicalProjectName!, files!, path, content, overwrite, cancellationToken).ConfigureAwait(false),
            cancellationToken,
            requireWrite: true).ConfigureAwait(false) ?? "";

    /// <summary>Starts a validated parent-agent task and returns its structured task identifier.</summary>
    [McpServerTool(Name = "start_agent_task", ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Starts an asynchronous parent agent using only existing project-enabled skills and built-in tools.")]
    public async Task<string> StartAgentTaskAsync(
        [Description("Exact project name")] string projectName,
        [Description("Direct task, at most 32,000 characters")] string task,
        [Description("Optional existing skill ids explicitly enabled for this project")] string[]? skillIds = null,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "start_agent_task",
            projectName,
            projectScoped: true,
            new { projectName, task, skillIds },
            async (files, settings, canonicalProjectName) =>
            {
                var permission = RequireStartCategory(settings, canonicalProjectName, ExternalTaskType.Agent);
                var payload = await ExternalAgentService.PrepareAgentAsync(
                    files!,
                    task,
                    skillIds,
                    permission.EnabledSkillIds,
                    permission.Delegation,
                    cancellationToken).ConfigureAwait(false);
                var started = await TaskManager.StartAsync(
                    ExternalTaskType.Agent,
                    canonicalProjectName!,
                    CreateTaskPayload(payload),
                    cancellationToken).ConfigureAwait(false);
                return JsonSerializer.Serialize(new { taskId = started.Id }, JsonOptions);
            },
            cancellationToken,
            requireWrite: true).ConfigureAwait(false) ?? "";

    /// <summary>Starts a child delegation through the existing bounded delegation service.</summary>
    [McpServerTool(Name = "start_delegation_task", ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Starts an asynchronous general or storyboard delegation with read-only child tools.")]
    public async Task<string> StartDelegationTaskAsync(
        [Description("Exact project name")] string projectName,
        [Description("Delegation purpose: general or storyboard")] string purpose,
        [Description("Task assigned to the child, at most 32,000 characters")] string task,
        [Description("Optional prior delegation id to repair in its parent session")] string? repairOf = null,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "start_delegation_task",
            projectName,
            projectScoped: true,
            new { projectName, purpose, task, repairOf },
            async (_, settings, canonicalProjectName) =>
            {
                RequireStartCategory(settings, canonicalProjectName, ExternalTaskType.Delegation);
                var payload = ExternalAgentService.PrepareDelegation(task, purpose, repairOf);
                var started = await TaskManager.StartAsync(
                    ExternalTaskType.Delegation,
                    canonicalProjectName!,
                    CreateTaskPayload(payload),
                    cancellationToken).ConfigureAwait(false);
                return JsonSerializer.Serialize(new { taskId = started.Id }, JsonOptions);
            },
            cancellationToken,
            requireWrite: true).ConfigureAwait(false) ?? "";

    /// <summary>Starts media generation with a server-allowlisted built-in workflow.</summary>
    [McpServerTool(Name = "start_media_generation", ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Starts asynchronous image or video generation without accepting provider URLs or workflow JSON.")]
    public async Task<string> StartMediaGenerationAsync(
        [Description("Exact project name")] string projectName,
        [Description("Media kind: image or video")] string kind,
        [Description("Server-allowlisted built-in workflow id")] string workflowId,
        [Description("Generation prompt")] string prompt,
        [Description("Optional existing project-relative input asset")] string? inputAssetPath = null,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "start_media_generation",
            projectName,
            projectScoped: true,
            new { projectName, kind, workflowId, prompt, inputAssetPath },
            async (files, settings, canonicalProjectName) =>
            {
                RequireStartCategory(settings, canonicalProjectName, ExternalTaskType.Media);
                var payload = _mediaService.Prepare(files!, kind, workflowId, prompt, inputAssetPath);
                var started = await TaskManager.StartAsync(
                    ExternalTaskType.Media,
                    canonicalProjectName!,
                    CreateTaskPayload(payload),
                    cancellationToken).ConfigureAwait(false);
                return JsonSerializer.Serialize(new { taskId = started.Id }, JsonOptions);
            },
            cancellationToken,
            requireWrite: true).ConfigureAwait(false) ?? "";

    /// <summary>Adds an existing image or video to the saved timeline.</summary>
    [McpServerTool(Name = "add_timeline_asset", ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Adds an image or probed-duration video to the saved timeline under the shared mutation lease.")]
    public async Task<string> AddTimelineAssetAsync(
        [Description("Exact project name")] string projectName,
        [Description("Existing project-relative image or video asset")] string assetPath,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "add_timeline_asset",
            projectName,
            projectScoped: true,
            new { projectName, assetPath },
            async (files, settings, canonicalProjectName) =>
            {
                RequireTaskCategory(settings, canonicalProjectName, ExternalTaskType.TimelineExport);
                var document = await _timelineService.AddAssetAsync(files!, assetPath, cancellationToken)
                    .ConfigureAwait(false);
                return JsonSerializer.Serialize(document, JsonOptions);
            },
            cancellationToken,
            requireWrite: true).ConfigureAwait(false) ?? "";

    /// <summary>Replaces the saved timeline's optional background audio.</summary>
    [McpServerTool(Name = "set_timeline_audio", ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Replaces background audio on the saved timeline under the shared mutation lease.")]
    public async Task<string> SetTimelineAudioAsync(
        [Description("Exact project name")] string projectName,
        [Description("Existing project-relative audio asset")] string assetPath,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "set_timeline_audio",
            projectName,
            projectScoped: true,
            new { projectName, assetPath },
            async (files, settings, canonicalProjectName) =>
            {
                RequireTaskCategory(settings, canonicalProjectName, ExternalTaskType.TimelineExport);
                var document = await _timelineService.SetAudioAsync(files!, assetPath, cancellationToken)
                    .ConfigureAwait(false);
                return JsonSerializer.Serialize(document, JsonOptions);
            },
            cancellationToken,
            requireWrite: true).ConfigureAwait(false) ?? "";

    /// <summary>Starts an MP4 export of the saved timeline using application-owned FFmpeg settings.</summary>
    [McpServerTool(Name = "start_timeline_export", ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Starts an asynchronous saved-timeline MP4 export without caller FFmpeg arguments or output paths.")]
    public async Task<string> StartTimelineExportAsync(
        [Description("Exact project name")] string projectName,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "start_timeline_export",
            projectName,
            projectScoped: true,
            new { projectName },
            async (_, settings, canonicalProjectName) =>
            {
                RequireStartCategory(settings, canonicalProjectName, ExternalTaskType.TimelineExport);
                _timelineService.ValidateExportConfiguration();
                var started = await TaskManager.StartAsync(
                    ExternalTaskType.TimelineExport,
                    canonicalProjectName!,
                    CreateTaskPayload(null),
                    cancellationToken).ConfigureAwait(false);
                return JsonSerializer.Serialize(new { taskId = started.Id }, JsonOptions);
            },
            cancellationToken,
            requireWrite: true).ConfigureAwait(false) ?? "";

    /// <summary>Returns a persisted task after checking its own project category permission.</summary>
    [McpServerTool(Name = "get_task_status", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Returns the persisted status, output, links, and timestamps for a category-authorized external task.")]
    public async Task<string> GetTaskStatusAsync(
        [Description("Exact project name")] string projectName,
        [Description("External task identifier")] string taskId,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "get_task_status",
            projectName,
            projectScoped: true,
            new { projectName, taskId },
            async (_, settings, canonicalProjectName) =>
            {
                var task = await TaskManager.GetAsync(
                    canonicalProjectName!, taskId, cancellationToken).ConfigureAwait(false);
                RequireTaskCategory(settings, canonicalProjectName, task.Type);
                return JsonSerializer.Serialize(task, JsonOptions);
            },
            cancellationToken,
            auditTaskId: taskId).ConfigureAwait(false) ?? "";

    /// <summary>Requests cooperative cancellation after checking the task's own project category permission.</summary>
    [McpServerTool(Name = "cancel_task", ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Requests and awaits cooperative cancellation of an owned, category-authorized external task.")]
    public async Task<string> CancelTaskAsync(
        [Description("Exact project name")] string projectName,
        [Description("External task identifier")] string taskId,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "cancel_task",
            projectName,
            projectScoped: true,
            new { projectName, taskId },
            async (_, settings, canonicalProjectName) =>
            {
                var current = await TaskManager.GetAsync(
                    canonicalProjectName!, taskId, cancellationToken).ConfigureAwait(false);
                RequireTaskCategory(settings, canonicalProjectName, current.Type);
                var canceled = await TaskManager.CancelAsync(
                    canonicalProjectName!, taskId, cancellationToken).ConfigureAwait(false);
                return JsonSerializer.Serialize(canceled, JsonOptions);
            },
            cancellationToken,
            auditTaskId: taskId).ConfigureAwait(false) ?? "";

    /// <summary>Lists discovered external MCP tools allowed by all client and project policies.</summary>
    [McpServerTool(Name = "list_external_mcp_tools", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Lists at most 100 discovered tools that are enabled for this project and external MCP access.")]
    public async Task<string> ListExternalMcpToolsAsync(
        [Description("Exact project name")] string projectName,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "list_external_mcp_tools",
            projectName,
            projectScoped: true,
            new { projectName },
            async (files, _, canonicalProjectName) =>
                await ExternalToolService.ListAsync(files!, canonicalProjectName!, cancellationToken).ConfigureAwait(false),
            cancellationToken,
            requireExternalMcp: true).ConfigureAwait(false) ?? "";

    /// <summary>Validates and invokes one explicitly approved external MCP tool without argument rewriting.</summary>
    [McpServerTool(Name = "call_external_mcp_tool", ReadOnly = false, Idempotent = false, OpenWorld = true)]
    [Description("Calls an allowlisted tool by client server id and original tool name; process execution is always denied.")]
    public async Task<string> CallExternalMcpToolAsync(
        [Description("Exact project name")] string projectName,
        [Description("Configured client MCP server id")] string serverId,
        [Description("Original discovered MCP tool name")] string toolName,
        [Description("JSON object validated against the discovered tool input schema")] JsonElement arguments,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "call_external_mcp_tool",
            projectName,
            projectScoped: true,
            new { projectName, serverId, toolName, arguments },
            async (files, _, canonicalProjectName) => await ExternalToolService.CallAsync(
                files!, canonicalProjectName!, serverId, toolName, arguments, cancellationToken).ConfigureAwait(false),
            cancellationToken,
            requireExternalMcp: true,
            auditExternalServerId: serverId,
            auditExternalToolName: toolName).ConfigureAwait(false) ?? "";

    /// <summary>Lists loaded plugin descriptors for an authorized project.</summary>
    [McpServerTool(Name = "list_plugin_tools", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists at most 100 plugin tools currently loaded for an authorized project.")]
    public async Task<string> ListPluginToolsAsync(
        [Description("Exact project name")] string projectName,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "list_plugin_tools",
            projectName,
            projectScoped: true,
            new { projectName },
            async (_, _, _) => await PluginToolService.ListAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false) ?? "";

    /// <summary>Invokes one current plugin tool through the shared guarded gateway.</summary>
    [McpServerTool(Name = "call_plugin_tool", ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Calls a currently loaded plugin tool by its exposed name with validated JSON arguments.")]
    public async Task<string> CallPluginToolAsync(
        [Description("Exact project name")] string projectName,
        [Description("Plugin-qualified exposed tool name")] string toolName,
        [Description("JSON object validated against the current plugin tool schema")] JsonElement arguments,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "call_plugin_tool",
            projectName,
            projectScoped: true,
            new { projectName, toolName, arguments },
            async (files, settings, canonicalProjectName) => await InvokePluginToolAsync(
                files!, settings!, canonicalProjectName!, toolName, arguments, cancellationToken).ConfigureAwait(false),
            cancellationToken,
            auditExternalToolName: toolName).ConfigureAwait(false) ?? "";

    private async Task<string> InvokePluginToolAsync(
        WorkspaceFiles files,
        McpServerSettings settings,
        string projectName,
        string toolName,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var writeAllowed = FindPermission(settings, projectName).Write;
        try
        {
            return await PluginToolService.CallAsync(
                files, toolName, arguments, writeAllowed, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException error) when (error.Message == "plugin_write_forbidden")
        {
            throw McpToolError.ProjectNotAllowed();
        }
        catch (InvalidOperationException error) when (error.Message == "plugin_unavailable")
        {
            throw McpToolError.NotFound(error.Message);
        }
        catch (InvalidOperationException error) when (error.Message == "plugin_tool_input_invalid")
        {
            throw McpToolError.Validation(error.Message);
        }
    }

    private async Task<string?> ExecuteAsync(
        string tool,
        string? projectName,
        bool projectScoped,
        object arguments,
        Func<WorkspaceFiles?, McpServerSettings, string?, Task<string?>> action,
        CancellationToken cancellationToken,
        bool requireWrite = false,
        string? auditTaskId = null,
        bool requireExternalMcp = false,
        string? auditExternalServerId = null,
        string? auditExternalToolName = null)
    {
        var settings = _settingsStore.Get();
        var httpContext = _httpContextAccessor.HttpContext;
        var stopwatch = Stopwatch.StartNew();
        var audit = new ExternalCallAudit
        {
            ClientIdHash = httpContext?.Items[McpAuthMiddleware.ClientIdHashKey] as string ?? "",
            ClientIp = httpContext?.Items[McpAuthMiddleware.ClientIpKey] as string ?? "",
            ProjectName = projectName ?? "",
            Tool = tool,
            TaskId = auditTaskId,
            ExternalServerId = auditExternalServerId,
            ExternalToolName = auditExternalToolName,
            StartedUtc = DateTime.UtcNow,
            ArgumentsPreview = JsonSerializer.Serialize(arguments, JsonOptions),
        };

        string? result = null;
        McpToolError? failure = null;
        OperationCanceledException? cancellation = null;
        WorkspaceFiles? files = null;
        try
        {
            files = Authorize(settings, tool, projectName, projectScoped, requireWrite, requireExternalMcp);
            if (files is not null)
                projectName = CanonicalizeProjectName(files);
            result = await action(files, settings, projectName).ConfigureAwait(false);
            if (tool is "start_agent_task" or "start_delegation_task" or
                "start_media_generation" or "start_timeline_export")
                audit.TaskId = ReadStartedTaskId(result);
            audit.Status = ExternalCallAuditStatus.Done;
            audit.ResultPreview = result ?? "";
        }
        catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested)
        {
            cancellation = error;
            audit.Status = ExternalCallAuditStatus.Canceled;
            audit.Error = "canceled";
        }
        catch (Exception error)
        {
            failure = McpToolError.FromException(error);
            audit.Status = failure.StatusCode == StatusCodes.Status403Forbidden
                ? ExternalCallAuditStatus.Denied
                : ExternalCallAuditStatus.Error;
            audit.Error = failure.Message;
        }

        stopwatch.Stop();
        audit.CompletedUtc = DateTime.UtcNow;
        audit.DurationMs = stopwatch.ElapsedMilliseconds;
        try
        {
            await CreateAuditStore(settings, files)
                .SaveAsync(audit, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            throw McpToolError.Internal();
        }

        if (cancellation is not null) ExceptionDispatchInfo.Capture(cancellation).Throw();
        if (failure is not null) throw failure;
        return result;
    }

    private ExternalTaskManager TaskManager =>
        _taskManager ?? throw new InvalidOperationException("The external task manager is not configured.");

    private ExternalMcpToolService ExternalToolService =>
        _externalToolService ?? throw new InvalidOperationException("The external MCP tool service is not configured.");

    private ExternalPluginToolService PluginToolService =>
        _pluginToolService ?? throw new InvalidOperationException("The external plugin tool service is not configured.");

    private ExternalTaskPayload CreateTaskPayload(object? payload)
    {
        var context = _httpContextAccessor.HttpContext;
        return new ExternalTaskPayload(
            payload,
            context?.Items[McpAuthMiddleware.ClientIdHashKey] as string ?? "",
            context?.Items[McpAuthMiddleware.ClientIpKey] as string ?? "");
    }

    private static McpProjectPermission RequireStartCategory(
        McpServerSettings settings,
        string? projectName,
        ExternalTaskType type)
    {
        var permission = FindPermission(settings, projectName);
        var allowed = type switch
        {
            ExternalTaskType.Agent => permission.Agent,
            ExternalTaskType.Delegation => permission.Agent && permission.Delegation,
            ExternalTaskType.Media => permission.Media,
            ExternalTaskType.TimelineExport => permission.Timeline,
            _ => false,
        };
        if (!allowed) throw McpToolError.ProjectNotAllowed();
        return permission;
    }

    private static void RequireTaskCategory(
        McpServerSettings settings,
        string? projectName,
        ExternalTaskType type)
    {
        var permission = FindPermission(settings, projectName);
        var allowed = type switch
        {
            ExternalTaskType.Agent => permission.Agent,
            ExternalTaskType.Delegation => permission.Delegation,
            ExternalTaskType.Media => permission.Media,
            ExternalTaskType.TimelineExport => permission.Timeline,
            _ => false,
        };
        if (!allowed) throw McpToolError.ProjectNotAllowed();
    }

    private static McpProjectPermission FindPermission(McpServerSettings settings, string? projectName) =>
        settings.Projects.FirstOrDefault(candidate =>
            string.Equals(candidate.ProjectName, projectName, StringComparison.OrdinalIgnoreCase))
        ?? throw McpToolError.ProjectNotAllowed();

    private static string? ReadStartedTaskId(string? result)
    {
        if (result is null) return null;
        using var document = JsonDocument.Parse(result);
        return document.RootElement.GetProperty("taskId").GetString();
    }

    private WorkspaceFiles? Authorize(
        McpServerSettings settings,
        string tool,
        string? projectName,
        bool projectScoped,
        bool requireWrite,
        bool requireExternalMcp)
    {
        if (!settings.Enabled || !settings.EnabledTools.Contains(tool, StringComparer.Ordinal))
            throw McpToolError.ToolDisabled();
        if (!projectScoped)
        {
            if (settings.Projects.Count == 0) throw McpToolError.ProjectNotAllowed();
            return null;
        }

        if (string.IsNullOrWhiteSpace(projectName)) throw McpToolError.ProjectNotAllowed();
        var permission = settings.Projects.FirstOrDefault(candidate =>
            string.Equals(candidate.ProjectName, projectName, StringComparison.OrdinalIgnoreCase));
        if (permission is null || !permission.Read || (requireWrite && !permission.Write) ||
            (requireExternalMcp && !permission.ExternalMcp))
            throw McpToolError.ProjectNotAllowed();
        return OpenProjectGuarded(permission.ProjectName);
    }

    private string CanonicalizeProjectName(WorkspaceFiles files)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return _projects.ListProjects()
            .Single(project => string.Equals(project.Directory, files.RootDirectory, comparison))
            .Name;
    }

    private ExternalCallAuditStore CreateAuditStore(
        McpServerSettings settings,
        WorkspaceFiles? files)
    {
        IWorkspaceFiles auditFiles;
        if (files is not null)
        {
            auditFiles = files;
        }
        else
        {
            // Authorization failures must never open the requested project.
            var auditRoot = Path.GetDirectoryName(_projects.RootDirectory) ?? _projects.RootDirectory;
            auditFiles = new WorkspaceFiles(auditRoot);
        }

        var secrets = new List<string> { settings.Token, settings.TlsCertificatePassword ?? "" };
        foreach (var server in _appSettings?.McpServers ?? [])
        {
            if (server.Environment is not null) secrets.AddRange(server.Environment.Values);
            if (server.Headers is not null) secrets.AddRange(server.Headers.Values);
        }

        return new ExternalCallAuditStore(auditFiles, secrets);
    }

    private WorkspaceFiles OpenProjectGuarded(string projectName)
    {
        var files = _projects.OpenProject(projectName);
        if (File.GetAttributes(files.RootDirectory).HasFlag(FileAttributes.ReparsePoint))
            throw new ArgumentException("Project root reparse points are not allowed.");
        return files;
    }
}
