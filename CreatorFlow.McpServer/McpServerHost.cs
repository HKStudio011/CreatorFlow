using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.FileHandlers;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Workspace;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CreatorFlow.McpServer;

/// <summary>Owns the optional selected-interface Kestrel listener without owning shared application services.</summary>
public sealed class McpServerHost : IAsyncDisposable
{
    private const int MaximumRequestBodyBytes = 64 * 1024;
    private readonly McpServerSettingsStore _settingsStore;
    private readonly ProjectStore _projectStore;
    private readonly AutomationManager _automationManager;
    private readonly AppSettings _appSettings;
    private readonly McpToolGateway? _mcpToolGateway;
    private readonly PluginCatalog? _pluginCatalog;
    private readonly PluginToolGateway? _pluginToolGateway;
    private readonly McpCertificateManager _certificateManager;
    private readonly bool _allowEphemeralPort;
    private readonly Func<Task>? _rebindBarrier;
    private readonly SemaphoreSlim _lifecycleSync = new(1, 1);
    private readonly object _observedSync = new();
    private WebApplication? _application;
    private X509Certificate2? _certificate;
    private McpServerHostState _observedState;
    private McpEndpoint? _observedEndpoint;

    /// <summary>Last observed lifecycle; never inferred from the Enabled setting.</summary>
    public McpServerHostState ObservedState
    {
        get { lock (_observedSync) return _observedState; }
    }

    /// <summary>Actual bound endpoint, or null until a listener has successfully bound.</summary>
    public McpEndpoint? ObservedEndpoint
    {
        get { lock (_observedSync) return _observedEndpoint; }
    }

    /// <summary>Creates the production host using the application's shared project and automation services.</summary>
    public McpServerHost(
        McpServerSettingsStore settingsStore,
        ProjectStore projectStore,
        AutomationManager automationManager,
        AppSettings? appSettings = null,
        McpToolGateway? mcpToolGateway = null,
        PluginCatalog? pluginCatalog = null,
        PluginToolGateway? pluginToolGateway = null)
        : this(
            settingsStore,
            projectStore,
            automationManager,
            new McpCertificateManager(),
            allowEphemeralPort: false,
            appSettings,
            mcpToolGateway,
            pluginCatalog,
            pluginToolGateway) { }

    internal McpServerHost(
        McpServerSettingsStore settingsStore,
        AutomationManager automationManager,
        McpCertificateManager certificateManager,
        bool allowEphemeralPort)
        : this(
            settingsStore,
            new ProjectStore(WorkspacePaths.GetDefaultRoot()),
            automationManager,
            certificateManager,
            allowEphemeralPort) { }

    internal McpServerHost(
        McpServerSettingsStore settingsStore,
        ProjectStore projectStore,
        AutomationManager automationManager,
        McpCertificateManager certificateManager,
        bool allowEphemeralPort,
        AppSettings? appSettings = null,
        McpToolGateway? mcpToolGateway = null,
        PluginCatalog? pluginCatalog = null,
        PluginToolGateway? pluginToolGateway = null,
        Func<Task>? rebindBarrier = null)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(projectStore);
        ArgumentNullException.ThrowIfNull(automationManager);
        ArgumentNullException.ThrowIfNull(certificateManager);
        _settingsStore = settingsStore;
        _projectStore = projectStore;
        _automationManager = automationManager;
        _appSettings = appSettings ?? new AppSettings();
        _mcpToolGateway = mcpToolGateway;
        _pluginCatalog = pluginCatalog;
        _pluginToolGateway = pluginToolGateway;
        _certificateManager = certificateManager;
        _allowEphemeralPort = allowEphemeralPort;
        _rebindBarrier = rebindBarrier;
    }

    /// <summary>
    /// Rebinds from the latest settings and returns the observed endpoint, or null when the server is OFF.
    /// Invalid settings fail before a new socket is opened.
    /// </summary>
    public async Task<McpEndpoint?> StartAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleSync.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await StartCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleSync.Release();
        }
    }

    private async Task<McpEndpoint?> StartCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            SetObserved(McpServerHostState.Starting, endpoint: null);
            await StopCoreAsync().ConfigureAwait(false);
            var settings = _settingsStore.Get();
            if (!settings.Enabled)
            {
                SetObserved(McpServerHostState.Stopped, endpoint: null);
                return null;
            }

            McpServerSettingsValidator.ValidateAndNormalize(settings, _allowEphemeralPort);
            var bindAddress = IPAddress.Parse(settings.BindAddress);

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = [],
                ApplicationName = typeof(McpServerHost).Assembly.FullName,
                EnvironmentName = Environments.Production,
            });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton(_settingsStore);
            builder.Services.AddSingleton(_projectStore);
            builder.Services.AddSingleton(_automationManager);
            builder.Services.AddSingleton(_appSettings);
            if (_mcpToolGateway is not null)
            {
                builder.Services.AddSingleton(_mcpToolGateway);
                builder.Services.AddSingleton<ExternalMcpToolService>();
            }
            if (_pluginCatalog is not null && _pluginToolGateway is not null)
            {
                builder.Services.AddSingleton(_pluginCatalog);
                builder.Services.AddSingleton(_pluginToolGateway);
                builder.Services.AddSingleton<ExternalPluginToolService>();
            }

            builder.Services.AddSingleton<ExternalAgentService>();
            builder.Services.AddSingleton<ExternalMediaService>();
            builder.Services.AddSingleton<ExternalTimelineService>();
            builder.Services.AddSingleton(sp =>
            {
                var agent = sp.GetRequiredService<ExternalAgentService>();
                var media = sp.GetRequiredService<ExternalMediaService>();
                var timeline = sp.GetRequiredService<ExternalTimelineService>();
                return new ExternalTaskManager(
                    sp.GetRequiredService<ProjectStore>(),
                    sp.GetRequiredService<AutomationManager>(),
                    (task, payload, context, cancellationToken) => task.Type switch
                    {
                        ExternalTaskType.Agent or ExternalTaskType.Delegation =>
                            agent.RunAsync(task, payload, context, cancellationToken),
                        ExternalTaskType.Media => media.RunAsync(task, payload, context, cancellationToken),
                        ExternalTaskType.TimelineExport => timeline.RunAsync(task, payload, context, cancellationToken),
                        _ => throw new ArgumentException("The external task category is not supported.", nameof(task)),
                    });
            });
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddMcpServer()
                .WithHttpTransport(options => options.Stateless = true)
                .WithTools<ExternalMcpTools>();

            X509Certificate2? certificate = null;
            string? fingerprint = null;
            if (settings.AllowPrivateNetwork)
            {
                fingerprint = _certificateManager.EnsureCertificate(settings);
                var keyStorage = OperatingSystem.IsWindows()
                    ? X509KeyStorageFlags.UserKeySet
                    : X509KeyStorageFlags.EphemeralKeySet;
                certificate = X509CertificateLoader.LoadPkcs12FromFile(
                    settings.TlsCertificatePath!, settings.TlsCertificatePassword, keyStorage);
            }

            builder.WebHost.ConfigureKestrel(options =>
            {
                options.AddServerHeader = false;
                options.Limits.MaxRequestBodySize = MaximumRequestBodyBytes;
                options.Listen(bindAddress, settings.Port, listen =>
                {
                    if (certificate is not null) listen.UseHttps(certificate);
                });
            });

            var application = builder.Build();
            application.UseMiddleware<McpErrorHandler>();
            application.UseMiddleware<McpAuthMiddleware>();
            application.MapGet("/health", () => Results.Json(new { status = "ok", version = 1 }));
            application.MapMcp("/mcp");
            application.MapFallback(context => McpErrorHandler.WriteAsync(
                context, StatusCodes.Status404NotFound, cancellationToken: context.RequestAborted));

            try
            {
                await application.StartAsync(cancellationToken).ConfigureAwait(false);
                var addresses = application.Services.GetRequiredService<IServer>().Features
                    .Get<IServerAddressesFeature>()?.Addresses;
                var boundAddress = addresses?.SingleOrDefault()
                    ?? throw new InvalidOperationException("MCP listener did not report its bound address.");
                var boundUri = new Uri(boundAddress);
                var endpointUri = new UriBuilder(
                    settings.AllowPrivateNetwork ? "https" : "http",
                    bindAddress.ToString(), boundUri.Port, "/mcp").Uri;
                _application = application;
                _certificate = certificate;
                var endpoint = new McpEndpoint(
                    endpointUri.AbsoluteUri, settings.AllowPrivateNetwork, fingerprint);
                SetObserved(McpServerHostState.Listening, endpoint);
                return endpoint;
            }
            catch
            {
                await application.DisposeAsync().ConfigureAwait(false);
                certificate?.Dispose();
                throw;
            }
        }
        catch
        {
            SetObserved(McpServerHostState.Error, endpoint: null);
            throw;
        }
    }

    /// <summary>Rotates the saved private-network certificate and rebinds an active listener.</summary>
    public async Task<McpEndpoint?> RotateCertificateAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleSync.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = _settingsStore.Get();
            McpServerSettingsValidator.ValidateAndNormalize(settings, _allowEphemeralPort);
            if (!settings.AllowPrivateNetwork)
                throw new InvalidOperationException("Certificate rotation requires saved private-network settings.");
            var rebind = ObservedState == McpServerHostState.Listening && ObservedEndpoint?.IsPrivateNetwork == true;
            _certificateManager.RotateCertificate(settings);
            if (!rebind) return null;
            if (_rebindBarrier is not null)
                await _rebindBarrier().ConfigureAwait(false);

            // The replacement is already durable; finish the rebind before publishing an observed result.
            return await StartCoreAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleSync.Release();
        }
    }

    /// <summary>Closes the listener and releases its certificate. Repeated calls are safe.</summary>
    public async Task StopAsync()
    {
        await _lifecycleSync.WaitAsync().ConfigureAwait(false);
        try
        {
            SetObserved(McpServerHostState.Stopping, endpoint: null);
            await StopCoreAsync().ConfigureAwait(false);
            SetObserved(McpServerHostState.Stopped, endpoint: null);
        }
        catch
        {
            SetObserved(McpServerHostState.Error, endpoint: null);
            throw;
        }
        finally
        {
            _lifecycleSync.Release();
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => new(StopAsync());

    internal void SetObserved(McpServerHostState state, McpEndpoint? endpoint)
    {
        lock (_observedSync)
        {
            _observedState = state;
            _observedEndpoint = endpoint;
        }
    }

    private async Task StopCoreAsync()
    {
        var application = _application;
        var certificate = _certificate;
        _application = null;
        _certificate = null;
        if (application is null)
        {
            certificate?.Dispose();
            return;
        }

        try
        {
            await application.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            await application.DisposeAsync().ConfigureAwait(false);
            certificate?.Dispose();
        }
    }
}

/// <summary>Composes the plugin services shared by the interactive host and external MCP server.</summary>
public static class PluginHostServiceCollectionExtensions
{
    /// <summary>Registers one catalog-backed plugin graph as application singletons.</summary>
    /// <param name="services">The host service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddPluginHostServices(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<PluginCatalog>();
        services.AddSingleton(sp => new FileHandlerRegistry(sp.GetRequiredService<PluginCatalog>()));
        services.AddSingleton(sp => new PluginToolGateway(
            sp.GetRequiredService<PluginCatalog>(),
            new McpRedactorFactory(sp.GetRequiredService<McpConfigurationStore>())));
        services.AddSingleton(sp => new PluginPackageStore(
            sp.GetRequiredService<AppSettings>(),
            sp.GetRequiredService<PluginCatalog>()));
        services.AddSingleton<PluginHostLifecycle>();
        return services;
    }
}

/// <summary>Starts and stops plugin-dependent host services in their required lifecycle order.</summary>
public sealed class PluginHostLifecycle
{
    private readonly Func<CancellationToken, Task> _loadInstalledAsync;
    private readonly Func<Task> _startAutomationAsync;
    private readonly Func<CancellationToken, Task> _startMcpAsync;
    private readonly Func<Task>? _stopMcpAsync;
    private readonly Func<Task>? _stopAutomationAsync;
    private readonly Func<CancellationToken, Task>? _cleanupPluginsAsync;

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
            cancellationToken => CleanupAsync(catalog, cancellationToken))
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
        Func<CancellationToken, Task>? cleanupPluginsAsync = null)
    {
        _loadInstalledAsync = loadInstalledAsync ?? throw new ArgumentNullException(nameof(loadInstalledAsync));
        _startAutomationAsync = startAutomationAsync ?? throw new ArgumentNullException(nameof(startAutomationAsync));
        _startMcpAsync = startMcpAsync ?? throw new ArgumentNullException(nameof(startMcpAsync));
        _stopMcpAsync = stopMcpAsync;
        _stopAutomationAsync = stopAutomationAsync;
        _cleanupPluginsAsync = cleanupPluginsAsync;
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
