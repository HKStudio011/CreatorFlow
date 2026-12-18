using CreatorFlow.PluginSdk;

namespace CreatorFlow.Core.Plugins;

/// <summary>Keeps one plugin contribution alive until an operation completes.</summary>
internal sealed class PluginOperationLease : IDisposable
{
    private readonly Action _release;
    private readonly CancellationTokenSource _cancellation;
    private IFileHandler? _handler;
    private IPluginTool? _tool;
    private PluginLoadContext _loadContext;
    private int _disposed;

    internal PluginOperationLease(
        IFileHandler? handler,
        IPluginTool? tool,
        PluginToolDescriptor? toolDescriptor,
        PluginLoadContext loadContext,
        CancellationTokenSource cancellation,
        Action release)
    {
        _handler = handler;
        _tool = tool;
        ToolDescriptor = toolDescriptor;
        _loadContext = loadContext;
        _cancellation = cancellation;
        CancellationToken = cancellation.Token;
        _release = release;
    }

    internal IFileHandler? Handler => _handler;

    internal IPluginTool? Tool => _tool;

    internal PluginToolDescriptor? ToolDescriptor { get; }

    internal PluginLoadContext LoadContext => _loadContext;

    internal CancellationToken CancellationToken { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _handler = null;
        _tool = null;
        _loadContext = null!;
        _cancellation.Dispose();
        _release();
    }
}
