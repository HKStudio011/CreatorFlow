using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CreatorFlow.Core.Workspace;
using Json.Schema;

namespace CreatorFlow.Core.Plugins;

/// <summary>Reads and validates plugin manifests without loading or executing plugin assemblies.</summary>
public static class PluginManifestLoader
{
    private const int SupportedSdkVersion = 1;
    private const int MaximumManifestBytes = 65_536;
    private const int MaximumSchemaBytes = 32_768;
    private const string ManifestError = "plugin_manifest_invalid";
    private const string SdkError = "plugin_sdk_incompatible";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
    };

    private static readonly Regex PluginIdPattern = CreatePattern(
        @"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*(?:\.[a-z][a-z0-9]*(?:-[a-z0-9]+)*)*$");
    private static readonly Regex LocalIdPattern = CreatePattern(
        @"^[a-z][a-z0-9]*(?:[_-][a-z0-9]+)*$");
    private static readonly Regex VersionPattern = CreatePattern(
        @"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-(?:0|[1-9][0-9]*|[0-9]*[a-zA-Z-][0-9a-zA-Z-]*)(?:\.(?:0|[1-9][0-9]*|[0-9]*[a-zA-Z-][0-9a-zA-Z-]*))*)?(?:\+[0-9a-zA-Z-]+(?:\.[0-9a-zA-Z-]+)*)?$");

    private static readonly HashSet<string> FieldTypes = new(StringComparer.Ordinal)
    {
        "text", "multiline", "number", "boolean", "select", "assetPath",
    };

    /// <summary>Reads a bounded <c>plugin.json</c> and validates its declarations and input schemas.</summary>
    /// <param name="packageDirectory">The local plugin package directory.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The validated manifest with empty optional collections normalized.</returns>
    /// <exception cref="InvalidDataException">
    /// The manifest is invalid (<c>plugin_manifest_invalid</c>) or targets another SDK major
    /// (<c>plugin_sdk_incompatible</c>). Messages never contain package paths or parser details.
    /// </exception>
    public static async Task<PluginManifest> ReadAsync(
        string packageDirectory,
        CancellationToken ct = default)
    {
        try
        {
            return await ReadCoreAsync(packageDirectory, ct).ConfigureAwait(false);
        }
        catch (InvalidDataException error) when (error.Message is ManifestError or SdkError)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new InvalidDataException(ManifestError);
        }
    }

    private static async Task<PluginManifest> ReadCoreAsync(string packageDirectory, CancellationToken ct)
    {
        var manifestPath = ResolvePackagePath(packageDirectory, "plugin.json");
        var bytes = await ReadManifestBytesAsync(manifestPath, ct).ConfigureAwait(false);
        var manifest = JsonSerializer.Deserialize<PluginManifest>(bytes, JsonOptions);

        if (manifest is null
            || string.IsNullOrWhiteSpace(manifest.Id)
            || !PluginIdPattern.IsMatch(manifest.Id)
            || string.IsNullOrWhiteSpace(manifest.Version)
            || !VersionPattern.IsMatch(manifest.Version)
            || string.IsNullOrWhiteSpace(manifest.EntryAssembly)
            || string.IsNullOrWhiteSpace(manifest.EntryType))
        {
            throw InvalidManifest();
        }

        if (manifest.SdkVersion != SupportedSdkVersion)
            throw new InvalidDataException(SdkError);

        var entryPath = ResolvePackagePath(packageDirectory, manifest.EntryAssembly);
        if (!File.Exists(entryPath))
            throw InvalidManifest();

        var fileHandlers = ValidateFileHandlers(manifest.FileHandlers ?? []);
        var nodes = ValidateNodes(manifest.Nodes ?? []);
        var tools = ValidateTools(manifest.Tools ?? []);
        return manifest with { FileHandlers = fileHandlers, Nodes = nodes, Tools = tools };
    }

    private static async Task<byte[]> ReadManifestBytesAsync(string manifestPath, CancellationToken ct)
    {
        await using var stream = new FileStream(
            manifestPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > MaximumManifestBytes)
            throw InvalidManifest();

        var buffer = new byte[MaximumManifestBytes + 1];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }

        if (total > MaximumManifestBytes)
            throw InvalidManifest();
        return buffer.AsSpan(0, total).ToArray();
    }

    private static string ResolvePackagePath(string packageDirectory, string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/');
        if (Path.IsPathRooted(relativePath)
            || normalized.StartsWith("/", StringComparison.Ordinal)
            || (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
            || normalized.Split('/').Contains("..", StringComparer.Ordinal))
        {
            throw InvalidManifest();
        }

        return WorkspacePaths.ResolveWithinNoReparsePoints(packageDirectory, normalized);
    }

    private static IReadOnlyList<string> ValidateFileHandlers(IReadOnlyList<string> handlers)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var handler in handlers)
        {
            if (string.IsNullOrWhiteSpace(handler) || !LocalIdPattern.IsMatch(handler) || !ids.Add(handler))
                throw InvalidManifest();
        }

        return handlers.ToArray();
    }

    private static IReadOnlyList<PluginNodeDefinition> ValidateNodes(IReadOnlyList<PluginNodeDefinition> nodes)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var validated = new List<PluginNodeDefinition>(nodes.Count);
        foreach (var node in nodes)
        {
            if (node is null
                || string.IsNullOrWhiteSpace(node.Id)
                || !LocalIdPattern.IsMatch(node.Id)
                || !ids.Add(node.Id)
                || node.SchemaVersion < 1
                || string.IsNullOrWhiteSpace(node.Title))
            {
                throw InvalidManifest();
            }

            validated.Add(node with { Fields = ValidateFields(node.Fields ?? []) });
        }

        return validated;
    }

    private static IReadOnlyList<PluginFieldDefinition> ValidateFields(IReadOnlyList<PluginFieldDefinition> fields)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var validated = new List<PluginFieldDefinition>(fields.Count);
        foreach (var field in fields)
        {
            if (field is null
                || string.IsNullOrWhiteSpace(field.Id)
                || !LocalIdPattern.IsMatch(field.Id)
                || !ids.Add(field.Id)
                || string.IsNullOrWhiteSpace(field.Title)
                || !FieldTypes.Contains(field.Type))
            {
                throw InvalidManifest();
            }

            var options = field.Options ?? [];
            if (field.Type == "select")
            {
                var optionValues = new HashSet<string>(StringComparer.Ordinal);
                if (options.Count == 0
                    || options.Any(string.IsNullOrWhiteSpace)
                    || options.Any(option => !optionValues.Add(option)))
                {
                    throw InvalidManifest();
                }
            }

            validated.Add(field with { Options = options.ToArray() });
        }

        return validated;
    }

    private static IReadOnlyList<PluginToolDefinition> ValidateTools(IReadOnlyList<PluginToolDefinition> tools)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var validated = new List<PluginToolDefinition>(tools.Count);
        foreach (var tool in tools)
        {
            if (tool is null
                || string.IsNullOrWhiteSpace(tool.Id)
                || !LocalIdPattern.IsMatch(tool.Id)
                || !ids.Add(tool.Id)
                || string.IsNullOrWhiteSpace(tool.Description)
                || tool.InputSchema.ValueKind == JsonValueKind.Undefined)
            {
                throw InvalidManifest();
            }

            var schemaText = tool.InputSchema.GetRawText();
            if (Encoding.UTF8.GetByteCount(schemaText) > MaximumSchemaBytes)
                throw InvalidManifest();

            _ = JsonSchema.FromText(schemaText);
            validated.Add(tool with { InputSchema = tool.InputSchema.Clone() });
        }

        return validated;
    }

    private static Regex CreatePattern(string pattern) =>
        new(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static InvalidDataException InvalidManifest() => new(ManifestError);
}
