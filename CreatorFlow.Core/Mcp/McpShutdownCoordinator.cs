using CreatorFlow.Core.Automations;

namespace CreatorFlow.Core.Mcp;

/// <summary>Coordinates idempotent host shutdown so automation stops before MCP connections are disposed.</summary>
public sealed class McpShutdownCoordinator
{
    private static readonly TimeSpan ProcessExitTimeout = TimeSpan.FromSeconds(5);
    private readonly Func<ValueTask> _stopAutomation;
    private readonly Func<ValueTask> _disposeConnections;
    private readonly object _sync = new();
    private Task? _shutdown;

    /// <summary>Creates a coordinator for the host-owned automation and MCP singletons.</summary>
    public McpShutdownCoordinator(AutomationManager automationManager, McpConnectionManager connectionManager)
    {
        ArgumentNullException.ThrowIfNull(automationManager);
        ArgumentNullException.ThrowIfNull(connectionManager);
        _stopAutomation = automationManager.DisposeAsync;
        _disposeConnections = connectionManager.DisposeAsync;
    }

    internal McpShutdownCoordinator(
        Func<ValueTask> stopAutomation,
        Func<ValueTask> disposeConnections)
    {
        ArgumentNullException.ThrowIfNull(stopAutomation);
        ArgumentNullException.ThrowIfNull(disposeConnections);
        _stopAutomation = stopAutomation;
        _disposeConnections = disposeConnections;
    }

    /// <summary>Starts the single shutdown sequence, returning the same task to every caller.</summary>
    public Task ShutdownAsync()
    {
        lock (_sync)
            return _shutdown ??= ShutdownCoreAsync();
    }

    /// <summary>Runs the shutdown backstop from a synchronous process-exit path with a five-second bound.</summary>
    public void ShutdownAtProcessExit() => ShutdownAtProcessExit(ProcessExitTimeout);

    internal void ShutdownAtProcessExit(TimeSpan timeout)
    {
        try
        {
            _ = ShutdownAsync().Wait(timeout);
        }
        catch (AggregateException)
        {
            // Process exit is best-effort; the same fault remains observable to asynchronous callers.
        }
    }

    private async Task ShutdownCoreAsync()
    {
        try
        {
            await _stopAutomation().ConfigureAwait(false);
        }
        finally
        {
            await _disposeConnections().ConfigureAwait(false);
        }
    }
}
