using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Timeline;
using CreatorFlow.Core.Workspace;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Server;

namespace CreatorFlow.McpServer;

/// <summary>External MCP tools guarded by live server, tool, project permissions, and the shared mutation lease.</summary>
[McpServerToolType]
public sealed class ExternalMcpTools
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly McpServerSettingsStore _settingsStore;
    private readonly ProjectStore _projects;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ExternalWriteService _writeService;

    /// <summary>Creates tools backed by shared project, automation, and authenticated HTTP services.</summary>
    public ExternalMcpTools(
        McpServerSettingsStore settingsStore,
        ProjectStore projects,
        IHttpContextAccessor httpContextAccessor,
        AutomationManager automationManager)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(httpContextAccessor);
        ArgumentNullException.ThrowIfNull(automationManager);
        _settingsStore = settingsStore;
        _projects = projects;
        _httpContextAccessor = httpContextAccessor;
        _writeService = new ExternalWriteService(automationManager);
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
            async (files, _, _) => await files!.ReadTextAsync(path, cancellationToken).ConfigureAwait(false),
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

    private async Task<string?> ExecuteAsync(
        string tool,
        string? projectName,
        bool projectScoped,
        object arguments,
        Func<WorkspaceFiles?, McpServerSettings, string?, Task<string?>> action,
        CancellationToken cancellationToken,
        bool requireWrite = false)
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
            StartedUtc = DateTime.UtcNow,
            ArgumentsPreview = JsonSerializer.Serialize(arguments, JsonOptions),
        };

        string? result = null;
        McpToolError? failure = null;
        OperationCanceledException? cancellation = null;
        WorkspaceFiles? files = null;
        try
        {
            files = Authorize(settings, tool, projectName, projectScoped, requireWrite);
            if (requireWrite && files is not null)
                projectName = CanonicalizeProjectName(files);
            result = await action(files, settings, projectName).ConfigureAwait(false);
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
            await CreateAuditStore(settings, projectScoped, projectName, files)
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

    private WorkspaceFiles? Authorize(
        McpServerSettings settings,
        string tool,
        string? projectName,
        bool projectScoped,
        bool requireWrite)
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
        if (permission is null || !permission.Read || (requireWrite && !permission.Write))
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
        bool projectScoped,
        string? projectName,
        WorkspaceFiles? files)
    {
        IWorkspaceFiles auditFiles;
        if (projectScoped)
        {
            // Denied calls still belong to the named project; never mix them into workspace audits.
            var configuredName = settings.Projects.FirstOrDefault(candidate =>
                string.Equals(candidate.ProjectName, projectName, StringComparison.OrdinalIgnoreCase))?.ProjectName;
            auditFiles = files ?? OpenProjectGuarded(configuredName ?? projectName ?? "");
        }
        else
        {
            var auditRoot = Path.GetDirectoryName(_projects.RootDirectory) ?? _projects.RootDirectory;
            auditFiles = new WorkspaceFiles(auditRoot);
        }

        return new ExternalCallAuditStore(
            auditFiles, [settings.Token, settings.TlsCertificatePassword ?? ""]);
    }

    private WorkspaceFiles OpenProjectGuarded(string projectName)
    {
        var files = _projects.OpenProject(projectName);
        if (File.GetAttributes(files.RootDirectory).HasFlag(FileAttributes.ReparsePoint))
            throw new ArgumentException("Project root reparse points are not allowed.");
        return files;
    }
}
