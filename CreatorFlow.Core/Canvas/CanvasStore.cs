using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Canvas;

/// <summary>
/// Loads/saves a project's <c>canvas.json</c> and applies canvas operations
/// (add/remove nodes and edges, move nodes, add assets) while keeping the
/// document consistent (no orphan edges).
/// </summary>
public sealed class CanvasStore
{
    private const string CanvasFileName = "canvas.json";
    private readonly IWorkspaceFiles _files;

    /// <summary>Binds the store to a project's file service.</summary>
    public CanvasStore(IWorkspaceFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = files;
    }

    /// <summary>
    /// Loads the canvas. Returns an empty document when <c>canvas.json</c> does
    /// not exist yet. Throws <see cref="System.Text.Json.JsonException"/> when
    /// the file is broken so the UI can offer creating a new canvas.
    /// </summary>
    public async Task<CanvasDocument> LoadAsync()
    {
        try
        {
            return await _files.ReadJsonAsync<CanvasDocument>(CanvasFileName).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return new CanvasDocument();
        }
    }

    /// <summary>Saves the whole canvas atomically.</summary>
    public Task SaveAsync(CanvasDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return _files.WriteJsonAsync(CanvasFileName, document);
    }

    /// <summary>Adds a node at the given canvas position and returns it.</summary>
    public CanvasNode AddNode(CanvasDocument document, CanvasNodeType type, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(document);
        var node = new CanvasNode { Type = type, X = x, Y = y };
        document.Nodes.Add(node);
        return node;
    }

    /// <summary>Updates a node's position.</summary>
    public void MoveNode(CanvasDocument document, string nodeId, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(document);
        var node = document.Nodes.FirstOrDefault(n => n.Id == nodeId)
            ?? throw new ArgumentException($"Node '{nodeId}' not found.", nameof(nodeId));
        node.X = x;
        node.Y = y;
    }

    /// <summary>Removes a node and every edge connected to it.</summary>
    public void RemoveNode(CanvasDocument document, string nodeId)
    {
        ArgumentNullException.ThrowIfNull(document);
        document.Nodes.RemoveAll(n => n.Id == nodeId);
        document.Edges.RemoveAll(e => e.Source == nodeId || e.Target == nodeId);
    }

    /// <summary>
    /// Connects two nodes. Rejects self-connections, duplicates, and edges whose
    /// endpoints do not exist.
    /// </summary>
    public CanvasEdge AddEdge(CanvasDocument document, string sourceId, string targetId)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (sourceId == targetId)
            throw new ArgumentException("Cannot connect a node to itself.");
        if (!document.Nodes.Any(n => n.Id == sourceId))
            throw new ArgumentException($"Source node '{sourceId}' not found.", nameof(sourceId));
        if (!document.Nodes.Any(n => n.Id == targetId))
            throw new ArgumentException($"Target node '{targetId}' not found.", nameof(targetId));
        if (document.Edges.Any(e => e.Source == sourceId && e.Target == targetId))
            throw new ArgumentException("This connection already exists.");

        var edge = new CanvasEdge { Source = sourceId, Target = targetId };
        document.Edges.Add(edge);
        return edge;
    }

    /// <summary>
    /// Copies a file from the user's machine into the project's <c>assets/</c>
    /// folder (created on first use) and returns the workspace-relative path.
    /// The copy is atomic and never overwrites an existing asset.
    /// </summary>
    public async Task<string> AddAssetAsync(string sourcePath)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException($"Asset file not found: '{sourcePath}'.", sourcePath);

        var target = "assets/" + Path.GetFileName(sourcePath);
        var full = WorkspacePaths.ResolveWithin(_files.RootDirectory, target);
        if (File.Exists(full))
            throw new IOException($"Asset already exists: '{target}'.");

        var directory = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(directory);

        var tempPath = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await Task.Run(() => File.Copy(sourcePath, tempPath)).ConfigureAwait(false);
            File.Move(tempPath, full, overwrite: false);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }

        return target;
    }

    /// <summary>
    /// Stream-based variant of <see cref="AddAssetAsync"/> (used by the Blazor
    /// file picker, which provides a stream instead of a filesystem path).
    /// </summary>
    public async Task<string> AddAssetStreamAsync(string fileName, Stream content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(content);

        var target = "assets/" + fileName;
        var full = WorkspacePaths.ResolveWithin(_files.RootDirectory, target);
        if (File.Exists(full))
            throw new IOException($"Asset already exists: '{target}'.");

        Directory.CreateDirectory(Path.GetDirectoryName(full)!);

        var tempPath = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = File.Create(tempPath))
                await content.CopyToAsync(output).ConfigureAwait(false);
            File.Move(tempPath, full, overwrite: false);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }

        return target;
    }
}
