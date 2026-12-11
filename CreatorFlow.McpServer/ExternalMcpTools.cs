using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Timeline;
using CreatorFlow.Core.Workspace;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Server;

namespace CreatorFlow.McpServer;

/// <summary>Read-only external MCP tools guarded by live server, tool, and project permissions.</summary>
[McpServerToolType]
public sealed class ExternalMcpTools
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly McpServerSettingsStore _settingsStore;
    private readonly ProjectStore _projects;
    private readonly IHttpContextAccessor _httpContextAccessor;

    /// <summary>Creates tools backed by the shared project store and authenticated HTTP context.</summary>
    public ExternalMcpTools(
        McpServerSettingsStore settingsStore,
        ProjectStore projects,
        IHttpContextAccessor httpContextAccessor)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(httpContextAccessor);
        _settingsStore = settingsStore;
        _projects = projects;
        _httpContextAccessor = httpContextAccessor;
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
            (_, settings) =>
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
            async (files, _) =>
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
            async (files, _) => await files!.ReadTextAsync(path, cancellationToken).ConfigureAwait(false),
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
            (files, _) =>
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
            async (files, _) =>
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

    private async Task<string?> ExecuteAsync(
        string tool,
        string? projectName,
        bool projectScoped,
        object arguments,
        Func<WorkspaceFiles?, McpServerSettings, Task<string?>> action,
        CancellationToken cancellationToken)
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
        try
        {
            var files = Authorize(settings, tool, projectName, projectScoped);
            result = await action(files, settings).ConfigureAwait(false);
            audit.Status = ExternalCallAuditStatus.Done;
            audit.ResultPreview = result ?? "";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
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
            await CreateAuditStore(settings).SaveAsync(audit, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            throw McpToolError.Internal();
        }

        if (failure is not null) throw failure;
        return result;
    }

    private WorkspaceFiles? Authorize(
        McpServerSettings settings,
        string tool,
        string? projectName,
        bool projectScoped)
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
        if (permission is null || !permission.Read) throw McpToolError.ProjectNotAllowed();
        var files = _projects.OpenProject(permission.ProjectName);
        if (File.GetAttributes(files.RootDirectory).HasFlag(FileAttributes.ReparsePoint))
            throw new ArgumentException("Project root reparse points are not allowed.");
        return files;
    }

    private ExternalCallAuditStore CreateAuditStore(McpServerSettings settings)
    {
        var auditRoot = Path.GetDirectoryName(_projects.RootDirectory) ?? _projects.RootDirectory;
        return new ExternalCallAuditStore(
            new WorkspaceFiles(auditRoot), [settings.Token, settings.TlsCertificatePassword ?? ""]);
    }
}
