using System.Text.Json;
using System.Text.Json.Serialization;
using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.ExternalMcp;

/// <summary>Serializes external project mutations with interactive and automation agent runs.</summary>
public sealed class ExternalWriteService
{
    private static readonly JsonSerializerOptions CanvasJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
    private readonly AutomationManager _automationManager;

    /// <summary>Binds writes to the application's shared automation lease and canvas notifications.</summary>
    public ExternalWriteService(AutomationManager automationManager)
    {
        ArgumentNullException.ThrowIfNull(automationManager);
        _automationManager = automationManager;
    }

    /// <summary>Creates and saves a text node in a freshly loaded project canvas.</summary>
    public Task<string> CreateTextNodeAsync(
        string projectName,
        IWorkspaceFiles files,
        string content,
        double x = 80,
        double y = 80,
        CancellationToken cancellationToken = default) =>
        MutateCanvasAsync(
            projectName,
            files,
            (store, document) => new CanvasTools(store, document).CreateTextNode(content, x, y),
            cancellationToken);

    /// <summary>Updates and saves a text node in a freshly loaded project canvas.</summary>
    public Task<string> UpdateTextNodeAsync(
        string projectName,
        IWorkspaceFiles files,
        string id,
        string content,
        CancellationToken cancellationToken = default) =>
        MutateCanvasAsync(
            projectName,
            files,
            (store, document) => new CanvasTools(store, document).UpdateTextNode(id, content),
            cancellationToken);

    /// <summary>Writes a UTF-8 file with exclusive default; root canvas writes are validated and notified.</summary>
    public async Task<string> WriteWorkspaceFileAsync(
        string projectName,
        IWorkspaceFiles files,
        string path,
        string content,
        bool overwrite = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        using var lease = await _automationManager.AcquireAgentRunLockAsync(cancellationToken).ConfigureAwait(false);
        var fullPath = WorkspacePaths.ResolveWithinNoReparsePoints(files.RootDirectory, path);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!string.Equals(
                fullPath,
                Path.Combine(files.RootDirectory, "canvas.json"),
                comparison))
        {
            ExternalWorkspaceFilePolicy.ValidateGenericWrite(files, path);
            await files.WriteAsync(path, content, exclusive: !overwrite, cancellationToken).ConfigureAwait(false);
            return "ok";
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(projectName);
        _ = JsonSerializer.Deserialize<CanvasDocument>(content, CanvasJsonOptions)
            ?? throw new JsonException("Canvas JSON must contain a document.");
        await files.WriteAsync(path, content, exclusive: !overwrite, cancellationToken).ConfigureAwait(false);
        _automationManager.NotifyCanvasChanged(projectName);
        return "ok";
    }

    private async Task<string> MutateCanvasAsync(
        string projectName,
        IWorkspaceFiles files,
        Func<CanvasStore, CanvasDocument, string> mutate,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectName);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(mutate);
        using var lease = await _automationManager.AcquireAgentRunLockAsync(cancellationToken).ConfigureAwait(false);
        var store = new CanvasStore(files);
        var document = await store.LoadAsync().ConfigureAwait(false);
        var result = mutate(store, document);
        await store.SaveAsync(document).ConfigureAwait(false);
        _automationManager.NotifyCanvasChanged(projectName);
        return result;
    }
}
