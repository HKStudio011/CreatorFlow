using System.Text;
using CreatorFlow.Core.Workspace;
using CreatorFlow.PluginSdk;

namespace CreatorFlow.Core.Plugins;

/// <summary>Bounds and scopes plugin text operations to one project workspace.</summary>
public sealed class PluginWorkspaceAdapter : IPluginWorkspace
{
    private const int MaximumTextBytes = 65_536;
    private readonly IWorkspaceFiles _files;
    private readonly ITextFileReader _reader;

    /// <summary>Binds plugin operations to an existing guarded workspace service.</summary>
    public PluginWorkspaceAdapter(IWorkspaceFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = files;
        _reader = files as ITextFileReader
            ?? throw new ArgumentException("The workspace must support guarded text streams.", nameof(files));
    }

    /// <inheritdoc />
    public string RootDirectory => _files.RootDirectory;

    /// <inheritdoc />
    public Task<Stream> OpenReadAsync(string path, CancellationToken ct = default) =>
        _reader.OpenReadAsync(path, ct);

    /// <inheritdoc />
    public async Task<string> ReadTextAsync(string path, CancellationToken ct = default)
    {
        await using var stream = await OpenReadAsync(path, ct).ConfigureAwait(false);
        var buffer = new byte[MaximumTextBytes + 1];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }

        if (total > MaximumTextBytes)
            throw new InvalidDataException("plugin_workspace_too_large");
        await using var bounded = new MemoryStream(buffer, 0, total, writable: false);
        using var reader = new StreamReader(bounded);
        return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task WriteTextAsync(string path, string content, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (Encoding.UTF8.GetByteCount(content) > MaximumTextBytes)
            throw new InvalidDataException("plugin_workspace_too_large");
        return _files.WriteAsync(path, content, exclusive: false, ct);
    }

    /// <inheritdoc />
    public Task CreateDirectoryAsync(string path, CancellationToken ct = default) =>
        _files.MkdirAsync(path, ct);
}
