using System.Text.Json;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Workspace;
using Microsoft.Extensions.AI;

namespace CreatorFlow.Core.ExternalMcp;

/// <summary>Lists and invokes explicitly approved external MCP tools.</summary>
public sealed class ExternalMcpToolService
{
    private const int MaximumListedTools = 100;
    private static readonly TimeSpan ProductionMaximumCallTimeout = TimeSpan.FromSeconds(60);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly McpToolGateway _gateway;
    private readonly McpServerSettingsStore _settingsStore;
    private readonly AutomationManager _automationManager;
    private readonly TimeSpan _maximumCallTimeout;

    /// <summary>Binds external calls to the shared gateway, live project permissions, and agent-run lease.</summary>
    public ExternalMcpToolService(
        McpToolGateway gateway,
        McpServerSettingsStore settingsStore,
        AutomationManager automationManager)
        : this(gateway, settingsStore, automationManager, ProductionMaximumCallTimeout)
    {
    }

    internal ExternalMcpToolService(
        McpToolGateway gateway,
        McpServerSettingsStore settingsStore,
        AutomationManager automationManager,
        TimeSpan maximumCallTimeout)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(automationManager);
        if (maximumCallTimeout <= TimeSpan.Zero || maximumCallTimeout > ProductionMaximumCallTimeout)
            throw new ArgumentOutOfRangeException(nameof(maximumCallTimeout));
        _gateway = gateway;
        _settingsStore = settingsStore;
        _automationManager = automationManager;
        _maximumCallTimeout = maximumCallTimeout;
    }

    /// <summary>Lists currently discovered tools permitted by client, external, and project policy.</summary>
    public async Task<string> ListAsync(
        IWorkspaceFiles files,
        string projectName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectName);
        var permission = RequirePermission(projectName);
        var snapshot = await _gateway.CreateExternalSnapshotCoreAsync(
            files,
            "external-mcp-list",
            permission,
            () => FindPermission(projectName),
            requestedToolIds: null,
            skillGrants: null,
            cancellationToken).ConfigureAwait(false);
        var tools = snapshot.Tools
            .OrderBy(tool => tool.Name, StringComparer.Ordinal)
            .Take(MaximumListedTools)
            .Select(tool =>
            {
                var serverId = McpToolNaming.TryGetServerId(tool.Name) ?? "";
                return new
                {
                    serverId,
                    toolName = tool.Name[(serverId.Length + 7)..],
                    exposedId = tool.Name,
                    description = tool.Description ?? "",
                    inputSchema = tool is AIFunction function ? function.JsonSchema : default(JsonElement?),
                };
            })
            .ToArray();
        var json = JsonSerializer.Serialize(new { tools }, JsonOptions);
        return Redact(json);
    }

    /// <summary>Validates and invokes one original tool name without rewriting its arguments.</summary>
    public async Task<string> CallAsync(
        IWorkspaceFiles files,
        string projectName,
        string serverId,
        string toolName,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectName);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        var permission = RequirePermission(projectName);
        string exposedId;
        try
        {
            exposedId = McpToolNaming.Create(serverId, toolName);
        }
        catch (ArgumentException)
        {
            throw new ExternalMcpToolValidationException();
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_maximumCallTimeout);
        try
        {
            var snapshot = await _gateway.CreateExternalSnapshotCoreAsync(
                files,
                "external-mcp-call",
                permission,
                () => FindPermission(projectName),
                [exposedId],
                skillGrants: null,
                timeout.Token).ConfigureAwait(false);
            if (snapshot.Tools.SingleOrDefault(tool => tool.Name == exposedId) is not AIFunction function)
                throw new ExternalMcpToolDeniedException();

            ExternalMcpToolPolicy.ValidateArguments(function.JsonSchema, arguments, timeout.Token);
            var aiArguments = new AIFunctionArguments();
            if (arguments.ValueKind == JsonValueKind.Object)
                foreach (var property in arguments.EnumerateObject())
                    aiArguments[property.Name] = property.Value.Clone();

            object? result;
            using (await _automationManager.AcquireAgentRunLockAsync(timeout.Token).ConfigureAwait(false))
            {
                // A fresh snapshot alone is insufficient: McpPolicyTool repeats the live policy check here.
                result = await function.InvokeAsync(aiArguments, timeout.Token).ConfigureAwait(false);
            }

            if (McpResultBudget.IsErrorResult(result)) throw new ExternalMcpToolInvocationException();
            var redactor = _gateway.CreateRedactor();
            var preview = redactor.CreatePreview(result);
            return ExternalSecretsRedactor().RedactAndCap(preview) ?? "";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException("The external MCP tool call timed out.");
        }
        catch (TimeoutException)
        {
            throw;
        }
        catch (McpPolicyDeniedException)
        {
            throw new ExternalMcpToolDeniedException();
        }
        catch (ExternalMcpToolDeniedException)
        {
            throw;
        }
        catch (ExternalMcpToolValidationException)
        {
            throw;
        }
        catch (ExternalMcpToolInvocationException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new ExternalMcpToolInvocationException();
        }
    }

    private McpProjectPermission RequirePermission(string projectName) =>
        FindPermission(projectName) is { Read: true, ExternalMcp: true } permission
            ? permission
            : throw new ExternalMcpToolDeniedException("project_not_allowed");

    private McpProjectPermission? FindPermission(string projectName) =>
        _settingsStore.Get().Projects.FirstOrDefault(candidate =>
            string.Equals(candidate.ProjectName, projectName, StringComparison.OrdinalIgnoreCase));

    private string Redact(string text) =>
        ExternalSecretsRedactor().Redact(_gateway.CreateRedactor().Redact(text)) ?? "";

    private McpRedactor ExternalSecretsRedactor()
    {
        var settings = _settingsStore.Get();
        return new McpRedactor([settings.Token, settings.TlsCertificatePassword ?? ""]);
    }
}
