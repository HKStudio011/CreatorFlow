using System.Text;
using System.Text.Json;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Workspace;
using CreatorFlow.PluginSdk;
using Json.Schema;
using Microsoft.Extensions.AI;

namespace CreatorFlow.Core.Plugins;

/// <summary>Creates agent tools and invokes current plugin contributions under guarded project contexts.</summary>
public sealed class PluginToolGateway
{
    private const int MaximumJsonBytes = 65_536;
    private static readonly EvaluationOptions SchemaEvaluation = new() { OutputFormat = OutputFormat.Flag };
    private static readonly McpRedactor EmptyRedactor = new();
    private readonly PluginCatalog _catalog;
    private readonly McpRedactorFactory? _redactorFactory;

    /// <summary>Binds tool discovery and lease acquisition to the shared live catalog.</summary>
    public PluginToolGateway(PluginCatalog catalog)
        : this(catalog, redactorFactory: null)
    {
    }

    /// <summary>Binds tool discovery to the catalog and result redaction to configured secrets.</summary>
    public PluginToolGateway(PluginCatalog catalog, McpRedactorFactory? redactorFactory)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        _catalog = catalog;
        _redactorFactory = redactorFactory;
    }

    /// <summary>Creates a snapshot of every currently loaded plugin tool in catalog order.</summary>
    public List<AITool> CreateTools(
        IWorkspaceFiles files,
        CanvasStore store,
        CanvasDocument document) =>
        CreateToolsCore(
            files,
            store,
            document,
            readOnlyOnly: false,
            writeAllowed: true,
            externalRestrictions: false);

    /// <summary>Creates plugin tools with the workspace restrictions used by external agents.</summary>
    public List<AITool> CreateTools(
        IWorkspaceFiles files,
        CanvasStore store,
        CanvasDocument document,
        bool externalRestrictions) =>
        CreateToolsCore(
            files,
            store,
            document,
            readOnlyOnly: false,
            writeAllowed: true,
            externalRestrictions);

    internal List<AITool> CreateReadOnlyTools(
        IWorkspaceFiles files,
        CanvasStore store,
        CanvasDocument document) =>
        CreateToolsCore(
            files,
            store,
            document,
            readOnlyOnly: true,
            writeAllowed: false,
            externalRestrictions: false);

    /// <summary>Creates the redactor bound to this gateway's configured secret source.</summary>
    internal McpRedactor CreateRedactor() => _redactorFactory?.Create() ?? EmptyRedactor;

    /// <summary>Validates and invokes a tool by name using its current descriptor and operation lease.</summary>
    public Task<string> InvokeAsync(
        IWorkspaceFiles files,
        CanvasStore store,
        CanvasDocument document,
        string exposedName,
        JsonElement arguments,
        bool writeAllowed,
        CancellationToken ct = default) =>
        InvokeCoreAsync(
            files,
            store,
            document,
            exposedName,
            arguments,
            writeAllowed,
            externalRestrictions: false,
            ct);

    /// <summary>Validates and invokes a tool under the workspace restrictions used by external callers.</summary>
    public Task<string> InvokeAsync(
        IWorkspaceFiles files,
        CanvasStore store,
        CanvasDocument document,
        string exposedName,
        JsonElement arguments,
        bool writeAllowed,
        bool externalRestrictions,
        CancellationToken ct = default) =>
        InvokeCoreAsync(
            files,
            store,
            document,
            exposedName,
            arguments,
            writeAllowed,
            externalRestrictions,
            ct);

    private async Task<string> InvokeCoreAsync(
        IWorkspaceFiles files,
        CanvasStore store,
        CanvasDocument document,
        string exposedName,
        JsonElement arguments,
        bool writeAllowed,
        bool externalRestrictions,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(exposedName);
        ct.ThrowIfCancellationRequested();
        if (Encoding.UTF8.GetByteCount(arguments.GetRawText()) > MaximumJsonBytes)
            throw new InvalidOperationException("plugin_tool_input_invalid");

        using var lease = _catalog.AcquireTool(exposedName, ct);
        var descriptor = lease.ToolDescriptor!;
        if (!descriptor.ReadOnly && !writeAllowed)
            throw new InvalidOperationException("plugin_write_forbidden");
        ValidateArguments(descriptor, arguments);

        var context = new PluginToolContext(
            new PluginWorkspaceAdapter(
                files,
                writeAllowed: !descriptor.ReadOnly,
                externalRestrictions),
            new PluginCanvasAdapter(
                _catalog, descriptor.PluginId, store, document, writeAllowed: !descriptor.ReadOnly));
        JsonElement result;
        try
        {
            result = await lease.Tool!.InvokeAsync(arguments, context, lease.CancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lease.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ArgumentException error) when (
            error.Message.StartsWith("plugin_tool_input_invalid", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("plugin_tool_input_invalid");
        }
        catch (InvalidOperationException error) when (
            error.Message == "plugin_write_forbidden")
        {
            throw;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new InvalidOperationException("plugin_tool_failed");
        }

        string output;
        try
        {
            var redactor = _redactorFactory?.Create() ?? EmptyRedactor;
            output = redactor.Redact(result.GetRawText()) ?? "null";
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new InvalidOperationException("plugin_tool_failed");
        }

        if (Encoding.UTF8.GetByteCount(output) > MaximumJsonBytes)
            throw new InvalidOperationException("plugin_tool_result_too_large");
        if (!descriptor.ReadOnly)
        {
            try
            {
                await store.SaveAsync(document).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                throw new InvalidOperationException("plugin_tool_failed");
            }
        }

        return output;
    }

    private static void ValidateArguments(PluginToolDescriptor descriptor, JsonElement arguments)
    {
        bool valid;
        try
        {
            valid = JsonSchema.FromText(descriptor.InputSchema.GetRawText())
                .Evaluate(arguments, SchemaEvaluation).IsValid;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new InvalidOperationException("plugin_tool_failed");
        }

        if (!valid) throw new InvalidOperationException("plugin_tool_input_invalid");
    }

    private List<AITool> CreateToolsCore(
        IWorkspaceFiles files,
        CanvasStore store,
        CanvasDocument document,
        bool readOnlyOnly,
        bool writeAllowed,
        bool externalRestrictions)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(document);
        var tools = new List<AITool>();
        foreach (var descriptor in _catalog.Current.Tools)
        {
            if (readOnlyOnly && !descriptor.ReadOnly) continue;
            tools.Add(new PluginAgentTool(
                this,
                files,
                store,
                document,
                descriptor.Name,
                descriptor.Description,
                descriptor.InputSchema.Clone(),
                writeAllowed,
                externalRestrictions));
        }

        return tools;
    }

    private static JsonElement ToJson(AIFunctionArguments arguments)
    {
        var values = new Dictionary<string, object?>(arguments.Count, StringComparer.Ordinal);
        foreach (var pair in arguments) values.Add(pair.Key, pair.Value);
        return JsonSerializer.SerializeToElement(values);
    }

    private sealed class PluginToolContext(IPluginWorkspace workspace, IPluginCanvas canvas) : IPluginToolContext
    {
        public IPluginWorkspace Workspace { get; } = workspace;
        public IPluginCanvas Canvas { get; } = canvas;
    }

    private sealed class PluginAgentTool : AIFunction
    {
        private readonly PluginToolGateway _gateway;
        private readonly IWorkspaceFiles _files;
        private readonly CanvasStore _store;
        private readonly CanvasDocument _document;
        private readonly string _name;
        private readonly string _description;
        private readonly JsonElement _schema;
        private readonly bool _writeAllowed;
        private readonly bool _externalRestrictions;

        internal PluginAgentTool(
            PluginToolGateway gateway,
            IWorkspaceFiles files,
            CanvasStore store,
            CanvasDocument document,
            string name,
            string description,
            JsonElement schema,
            bool writeAllowed,
            bool externalRestrictions)
        {
            _gateway = gateway;
            _files = files;
            _store = store;
            _document = document;
            _name = name;
            _description = description;
            _schema = schema;
            _writeAllowed = writeAllowed;
            _externalRestrictions = externalRestrictions;
        }

        public override string Name => _name;
        public override string Description => _description;
        public override JsonElement JsonSchema => _schema;

        protected override async ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken) =>
            await _gateway.InvokeAsync(
                _files,
                _store,
                _document,
                _name,
                ToJson(arguments),
                _writeAllowed,
                _externalRestrictions,
                cancellationToken).ConfigureAwait(false);
    }
}
