using CreatorFlow.Core.Workspace;
using CreatorFlow.PluginSdk;

namespace CreatorFlow.Core.FileHandlers;

/// <summary>Selects a file handler and creates previews through a guarded file reader.</summary>
public sealed class FileHandlerRegistry
{
    private readonly IReadOnlyList<IFileHandler> _handlers;
    private readonly UnsupportedFileHandler _unsupported = new();

    /// <summary>Initializes the registry with custom handlers or the built-in handlers.</summary>
    /// <param name="handlers">Optional handlers in selection order.</param>
    public FileHandlerRegistry(IEnumerable<IFileHandler>? handlers = null)
    {
        _handlers = handlers?.ToArray() ??
        [
            new ImageFileHandler(),
            new VideoFileHandler(),
            new AudioFileHandler(),
            new MarkdownFileHandler(),
            new TextFileHandler(),
            _unsupported,
        ];
    }

    /// <summary>Finds the first handler for a path, or the unsupported fallback.</summary>
    /// <param name="path">The workspace-relative file path.</param>
    /// <returns>The selected handler.</returns>
    public IFileHandler GetHandler(string path) =>
        _handlers.FirstOrDefault(handler => handler.CanHandle(path)) ?? _unsupported;

    /// <summary>Creates a preview using the handler selected for the path.</summary>
    /// <param name="files">The guarded workspace file reader.</param>
    /// <param name="path">The workspace-relative file path.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The selected handler's preview.</returns>
    public Task<FilePreview> PreviewAsync(
        ITextFileReader files, string path, CancellationToken ct = default)
    {
        WorkspacePaths.ResolveWithinNoReparsePoints(files.RootDirectory, path);
        return GetHandler(path).PreviewAsync(files, path, ct);
    }
}
