using System.Text.Json;
using System.Text.Json.Nodes;
using CreatorFlow.Core.Canvas;
using CreatorFlow.PluginSdk;

namespace CreatorFlow.Core.Plugins;

/// <summary>Restricts canvas mutations to one plugin's currently compatible declarative nodes.</summary>
public sealed class PluginCanvasAdapter : IPluginCanvas
{
    private readonly PluginCatalog _catalog;
    private readonly string _pluginId;
    private readonly CanvasStore _store;
    private readonly CanvasDocument _document;
    private readonly bool _writeAllowed;

    /// <summary>Binds a plugin to the shared canvas document without taking ownership of persistence.</summary>
    public PluginCanvasAdapter(
        PluginCatalog catalog, string pluginId, CanvasStore store, CanvasDocument document)
        : this(catalog, pluginId, store, document, writeAllowed: true)
    {
    }

    internal PluginCanvasAdapter(
        PluginCatalog catalog,
        string pluginId,
        CanvasStore store,
        CanvasDocument document,
        bool writeAllowed)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(document);
        _catalog = catalog;
        _pluginId = pluginId;
        _store = store;
        _document = document;
        _writeAllowed = writeAllowed;
    }

    /// <inheritdoc />
    public Task<string> CreateNodeAsync(
        string nodeId, JsonObject properties, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureWriteAllowed();
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentNullException.ThrowIfNull(properties);
        var schema = CurrentSchema($"{_pluginId}:{nodeId}");
        ValidateProperties(schema, properties);
        var offset = _document.Nodes.Count;
        var node = _store.AddPluginNode(
            _document,
            $"{_pluginId}:{schema.Id}",
            schema.SchemaVersion,
            x: 80 + offset * 40,
            y: 80 + offset * 30);
        node.Data.PluginProperties = (JsonObject)properties.DeepClone();
        return Task.FromResult(node.Id);
    }

    /// <inheritdoc />
    public Task UpdateNodeAsync(
        string canvasNodeId, JsonObject properties, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureWriteAllowed();
        ArgumentException.ThrowIfNullOrWhiteSpace(canvasNodeId);
        ArgumentNullException.ThrowIfNull(properties);
        var node = _document.Nodes.FirstOrDefault(candidate => candidate.Id == canvasNodeId);
        if (node?.Type != CanvasNodeType.Plugin
            || node.Data.PluginType?.StartsWith(_pluginId + ":", StringComparison.Ordinal) != true)
        {
            throw new InvalidOperationException("plugin_node_forbidden");
        }

        var schema = CurrentSchema(node.Data.PluginType);
        if (node.Data.PluginSchemaVersion != schema.SchemaVersion)
            throw new InvalidOperationException("plugin_schema_incompatible");
        ValidateProperties(schema, properties);
        node.Data.PluginProperties = (JsonObject)properties.DeepClone();
        return Task.CompletedTask;
    }

    private void EnsureWriteAllowed()
    {
        if (!_writeAllowed) throw new InvalidOperationException("plugin_write_forbidden");
    }

    private PluginNodeDefinition CurrentSchema(string pluginType)
    {
        if (!_catalog.Current.NodeSchemas.TryGetValue(pluginType, out var schema))
            throw new InvalidOperationException("plugin_unavailable");
        return schema;
    }

    private static void ValidateProperties(PluginNodeDefinition schema, JsonObject properties)
    {
        foreach (var field in schema.Fields)
        {
            if (!properties.TryGetPropertyValue(field.Id, out var value) || value is null)
            {
                if (field.Required) throw InvalidProperties();
                continue;
            }

            var valid = value is JsonValue jsonValue && field.Type switch
            {
                "text" or "multiline" or "assetPath" => jsonValue.GetValueKind() == JsonValueKind.String,
                "number" => jsonValue.GetValueKind() == JsonValueKind.Number,
                "boolean" => jsonValue.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
                "select" => jsonValue.GetValueKind() == JsonValueKind.String
                    && field.Options.Contains(jsonValue.GetValue<string>(), StringComparer.Ordinal),
                _ => false,
            };
            if (!valid) throw InvalidProperties();
        }
    }

    private static InvalidOperationException InvalidProperties() => new("plugin_properties_invalid");
}
