using System.Reflection;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.FileHandlers;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using CreatorFlow.PluginSdk;
using CreatorFlow.Test.ExternalMcp;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CreatorFlow.Test.Plugins;

public sealed class PluginHostRegistrationTests
{
    private const string PluginId = "sample.cfnote";
    private static readonly string SamplePackage = Path.Combine(AppContext.BaseDirectory, "sample.cfnote");

    [Fact]
    public async Task AddPluginHostServices_SharesOneCatalogGatewayStoreAndCatalogBackedRegistry()
    {
        await using var fixture = await Fixture.CreateAsync();
        var services = new ServiceCollection();
        services.AddSingleton(fixture.Settings);
        services.AddSingleton(new McpConfigurationStore(fixture.Settings));
        services.AddPluginHostServices();

        using var provider = services.BuildServiceProvider(validateScopes: true);
        var catalog = provider.GetRequiredService<PluginCatalog>();
        fixture.Track(catalog);
        var gateway = provider.GetRequiredService<PluginToolGateway>();
        var packages = provider.GetRequiredService<PluginPackageStore>();
        var registry = provider.GetRequiredService<FileHandlerRegistry>();

        Assert.Same(catalog, provider.GetRequiredService<PluginCatalog>());
        Assert.Same(gateway, provider.GetRequiredService<PluginToolGateway>());
        Assert.Same(packages, provider.GetRequiredService<PluginPackageStore>());
        Assert.Same(registry, provider.GetRequiredService<FileHandlerRegistry>());
        Assert.Equal(FilePreviewKind.Image, registry.GetHandler("assets/built-in.png").Kind);

        await packages.InstallOrUpdateAsync(SamplePackage, TestContext.Current.CancellationToken);

        Assert.NotEmpty(catalog.Current.Handlers);
        Assert.Equal("cfnote", registry.GetHandler("assets/plugin.cfnote").Id);
        Assert.Equal(FilePreviewKind.Image, registry.GetHandler("assets/built-in.png").Kind);
    }

    [Fact]
    public async Task AddPluginHostServices_ResolvesSharedProcessExitLifecycle()
    {
        await using var fixture = await Fixture.CreateAsync();
        var projects = new ProjectStore(Path.Combine(fixture.Root, "projects"));
        var externalSettings = new McpServerSettingsStore(fixture.Settings);
        var configuration = new McpConfigurationStore(fixture.Settings);
        var connections = new McpConnectionManager(configuration);
        var services = new ServiceCollection();
        services.AddSingleton(fixture.Settings);
        services.AddSingleton(projects);
        services.AddSingleton(externalSettings);
        services.AddSingleton(configuration);
        services.AddSingleton(connections);
        services.AddSingleton(new McpToolGateway(configuration, connections, externalSettings));
        services.AddSingleton(sp => new AutomationManager(
            projects,
            new ExternalMcpUnusedChatClient(),
            sp.GetRequiredService<McpToolGateway>(),
            sp.GetRequiredService<PluginToolGateway>()));
        services.AddSingleton(sp => new McpServerHost(
            externalSettings,
            projects,
            sp.GetRequiredService<AutomationManager>(),
            fixture.Settings,
            sp.GetRequiredService<McpToolGateway>(),
            sp.GetRequiredService<PluginCatalog>(),
            sp.GetRequiredService<PluginToolGateway>()));
        services.AddSingleton(sp => new McpShutdownCoordinator(
            sp.GetRequiredService<AutomationManager>(),
            connections));
        services.AddPluginHostServices();

        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var lifecycle = provider.GetRequiredService<PluginHostLifecycle>();

        Assert.Same(lifecycle, provider.GetRequiredService<PluginHostLifecycle>());
        Assert.NotNull(typeof(PluginHostLifecycle).GetMethod(
            "ShutdownAtProcessExit",
            BindingFlags.Instance | BindingFlags.Public));
    }

    [Fact]
    public async Task PluginHostLifecycle_StartsAutomationAndMcpOnlyAfterEnabledPackagesLoad()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Packages.InstallOrUpdateAsync(SamplePackage, TestContext.Current.CancellationToken);
        var restartCatalog = new PluginCatalog(TimeSpan.FromMilliseconds(300));
        fixture.Track(restartCatalog);
        var restartPackages = new PluginPackageStore(fixture.Settings, restartCatalog);
        var events = new List<string>();
        var lifecycle = new PluginHostLifecycle(
            loadInstalledAsync: cancellationToken =>
            {
                events.Add("plugins");
                return restartPackages.LoadInstalledAsync(cancellationToken);
            },
            startAutomationAsync: () =>
            {
                events.Add("automation");
                return Task.CompletedTask;
            },
            startMcpAsync: _ =>
            {
                events.Add("mcp");
                return Task.CompletedTask;
            });

        await lifecycle.StartAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["plugins", "automation", "mcp"], events);
        Assert.Equal(PluginStatus.Loaded, restartCatalog.Current.Plugins[PluginId].Status);
    }

    [Fact]
    public async Task PluginHostLifecycle_StopsMcpAndAutomationBeforeBoundedPluginCleanup()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Packages.InstallOrUpdateAsync(SamplePackage, TestContext.Current.CancellationToken);
        var events = new List<string>();
        var lifecycle = new PluginHostLifecycle(
            loadInstalledAsync: _ => Task.CompletedTask,
            startAutomationAsync: () => Task.CompletedTask,
            startMcpAsync: _ => Task.CompletedTask,
            stopMcpAsync: () =>
            {
                events.Add("mcp");
                return Task.CompletedTask;
            },
            stopAutomationAsync: () =>
            {
                events.Add("automation");
                return Task.CompletedTask;
            },
            cleanupPluginsAsync: cancellationToken =>
            {
                events.Add("plugins");
                return PluginHostLifecycle.CleanupAsync(fixture.Catalog, cancellationToken);
            });

        await lifecycle.ShutdownAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["mcp", "automation", "plugins"], events);
        Assert.Equal(PluginStatus.Unloaded, fixture.Catalog.Current.Plugins[PluginId].Status);
    }

    [Fact]
    public async Task PluginHostLifecycle_ProcessExit_StopsListenerBeforeCoordinatorAndBoundedPluginCleanup()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Packages.InstallOrUpdateAsync(SamplePackage, TestContext.Current.CancellationToken);
        var events = new List<string>();
        var lifecycle = new PluginHostLifecycle(
            loadInstalledAsync: _ => Task.CompletedTask,
            startAutomationAsync: () => Task.CompletedTask,
            startMcpAsync: _ => Task.CompletedTask,
            stopMcpAsync: () =>
            {
                events.Add("mcp");
                return Task.CompletedTask;
            },
            stopAutomationAsync: () =>
            {
                events.Add("automation/mcp");
                return Task.CompletedTask;
            },
            cleanupPluginsAsync: cancellationToken =>
            {
                events.Add("plugins");
                return PluginHostLifecycle.CleanupAsync(fixture.Catalog, cancellationToken);
            },
            shutdownAtProcessExit: () => events.Add("automation/mcp"));

        lifecycle.ShutdownAtProcessExit();

        Assert.Equal(["mcp", "automation/mcp", "plugins"], events);
        Assert.Equal(PluginStatus.Unloaded, fixture.Catalog.Current.Plugins[PluginId].Status);
    }

    [Fact]
    public async Task PluginHostCleanup_HeldLease_ReturnsPendingWithoutInfiniteWait()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Packages.InstallOrUpdateAsync(SamplePackage, TestContext.Current.CancellationToken);
        using var lease = fixture.Catalog.AcquireTool(
            "plugin__sample.cfnote__slow_note",
            TestContext.Current.CancellationToken);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await PluginHostLifecycle.CleanupAsync(fixture.Catalog, timeout.Token);

        Assert.Equal(
            PluginStatus.UnloadPending,
            fixture.Catalog.Current.Plugins[PluginId].Status);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly List<PluginCatalog> _catalogs = [];

        private Fixture(string root)
        {
            Root = root;
            SettingsPath = Path.Combine(root, "settings.json");
            Settings = AppSettings.Load(SettingsPath);
            Catalog = new PluginCatalog(TimeSpan.FromMilliseconds(300));
            _catalogs.Add(Catalog);
            Packages = new PluginPackageStore(Settings, Catalog);
        }

        public string Root { get; }
        public string SettingsPath { get; }
        public AppSettings Settings { get; }
        public PluginCatalog Catalog { get; }
        public PluginPackageStore Packages { get; }

        public void Track(PluginCatalog catalog) => _catalogs.Add(catalog);

        public static Task<Fixture> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "cf-plugin-host-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            return Task.FromResult(new Fixture(root));
        }

        public async ValueTask DisposeAsync()
        {
            using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            foreach (var catalog in _catalogs)
                await PluginHostLifecycle.CleanupAsync(catalog, cleanupTimeout.Token);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (true)
            {
                try
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
                    return;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    if (DateTime.UtcNow >= deadline) throw;
                    await Task.Delay(10);
                }
            }
        }
    }
}