using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Plugins;

namespace CreatorFlow.McpServer;

/// <summary>Starts and stops plugin-dependent host services in their required lifecycle order.</summary>
public sealed class PluginHostLifecycle
{
    private static readonly TimeSpan ProcessExitCleanupTimeout = TimeSpan.FromSeconds(5);
    private readonly Func<CancellationToken, Task> _loadInstalledAsync;
    private readonly Func<Task> _startAutomationAsync;
    private readonly Func<CancellationToken, Task> _startMcpAsync;
    private readonly Func<Task>? _stopMcpAsync;
    private readonly Func<Task>? _stopAutomationAsync;
    private readonly Func<CancellationToken, Task>? _cleanupPluginsAsync;
    private readonly Action? _shutdownAtProcessExit;

    /// <summary>Creates the production lifecycle from shared host services.</summary>
    public PluginHostLifecycle(
        PluginPackageStore packages,
        PluginCatalog catalog,
        AutomationManager automation,
        McpServerHost host,
        McpShutdownCoordinator shutdown)
        : this(
            packages.LoadInstalledAsync,
            () =>
            {
                automation.Start();
                return Task.CompletedTask;
            },
            host.StartAsync,
            host.StopAsync,
            shutdown.ShutdownAsync,
            cancellationToken => CleanupAsync(catalog, cancellationToken),
            shutdown.ShutdownAtProcessExit)
    {
        ArgumentNullException.ThrowIfNull(packages);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(automation);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(shutdown);
    }

    internal PluginHostLifecycle(
        Func<CancellationToken, Task> loadInstalledAsync,
        Func<Task> startAutomationAsync,
        Func<CancellationToken, Task> startMcpAsync,
        Func<Task>? stopMcpAsync = null,
        Func<Task>? stopAutomationAsync = null,
        Func<CancellationToken, Task>? cleanupPluginsAsync = null,
        Action? shutdownAtProcessExit = null)
    {
        _loadInstalledAsync = loadInstalledAsync ?? throw new ArgumentNullException(nameof(loadInstalledAsync));
        _startAutomationAsync = startAutomationAsync ?? throw new ArgumentNullException(nameof(startAutomationAsync));
        _startMcpAsync = startMcpAsync ?? throw new ArgumentNullException(nameof(startMcpAsync));
        _stopMcpAsync = stopMcpAsync;
        _stopAutomationAsync = stopAutomationAsync;
        _cleanupPluginsAsync = cleanupPluginsAsync;
        _shutdownAtProcessExit = shutdownAtProcessExit;
    }

    /// <summary>Loads enabled packages before automation or the external MCP listener starts.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _loadInstalledAsync(cancellationToken).ConfigureAwait(false);
        await _startAutomationAsync().ConfigureAwait(false);
        await _startMcpAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stops the listener and automation before requesting bounded plugin cleanup.</summary>
    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        if (_stopMcpAsync is not null) await _stopMcpAsync().ConfigureAwait(false);
        if (_stopAutomationAsync is not null) await _stopAutomationAsync().ConfigureAwait(false);
        if (_cleanupPluginsAsync is not null)
            await _cleanupPluginsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stops the listener, coordinated MCP shutdown, and plugins from the synchronous process-exit path.</summary>
    public void ShutdownAtProcessExit()
    {
        try
        {
            _stopMcpAsync?.Invoke().GetAwaiter().GetResult();
        }
        catch
        {
            // Best effort: shared-client cleanup must still run.
        }

        if (_shutdownAtProcessExit is not null)
            _shutdownAtProcessExit();
        else if (_stopAutomationAsync is not null)
            _stopAutomationAsync().GetAwaiter().GetResult();

        if (_cleanupPluginsAsync is null) return;

        try
        {
            using var cleanupTimeout = new CancellationTokenSource(ProcessExitCleanupTimeout);
            _cleanupPluginsAsync(cleanupTimeout.Token).GetAwaiter().GetResult();
        }
        catch
        {
            // Pending unload is reported by the catalog, not treated as a shutdown fault.
        }
    }

    /// <summary>Unloads current plugins without treating an unconfirmed collectible unload as success.</summary>
    public static async Task CleanupAsync(PluginCatalog catalog, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        foreach (var descriptor in catalog.Current.Plugins.Values.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                _ = await catalog.UnloadAsync(descriptor.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
