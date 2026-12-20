using System.Text.Json;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Plugins;

/// <summary>Lists and invokes live plugin tools for an already authorized external MCP project.</summary>
public sealed class ExternalPluginToolService
{
    private const int MaximumListedTools = 100;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly PluginCatalog _catalog;
    private readonly PluginToolGateway _gateway;
    private readonly AutomationManager _automationManager;

    /// <summary>Binds generic MCP tool access to the shared catalog, gateway, and agent-run lease.</summary>
    public ExternalPluginToolService(
        PluginCatalog catalog,
        PluginToolGateway gateway,
        AutomationManager automationManager)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(automationManager);
        _catalog = catalog;
        _gateway = gateway;
        _automationManager = automationManager;
    }

    /// <summary>Lists at most 100 descriptors from the catalog snapshot current at request time.</summary>
    public Task<string> ListAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tools = _catalog.Current.Tools
            .Take(MaximumListedTools)
            .Select(descriptor => new
            {
                name = descriptor.Name,
                pluginId = descriptor.PluginId,
                id = descriptor.Id,
                description = descriptor.Description,
                readOnly = descriptor.ReadOnly,
                inputSchema = descriptor.InputSchema,
            })
            .ToArray();
        var json = JsonSerializer.Serialize(new { tools }, JsonOptions);
        return Task.FromResult(_gateway.CreateRedactor().Redact(json) ?? json);
    }

    /// <summary>Loads the project canvas and invokes the tool through its current leased descriptor.</summary>
    public async Task<string> CallAsync(
        IWorkspaceFiles files,
        string toolName,
        JsonElement arguments,
        bool writeAllowed,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        using var lease = await _automationManager
            .AcquireAgentRunLockAsync(cancellationToken)
            .ConfigureAwait(false);
        var store = new CanvasStore(files);
        var document = await store.LoadAsync().ConfigureAwait(false);
        return await _gateway.InvokeAsync(
            files,
            store,
            document,
            toolName,
            arguments,
            writeAllowed,
            externalRestrictions: true,
            cancellationToken).ConfigureAwait(false);
    }
}
