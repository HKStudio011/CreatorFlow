using CreatorFlow.Core.Platform;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.FileHandlers;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Mcp;
using Microsoft.Extensions.Logging;

namespace CreatorFlow.App
{
    public static class MauiProgram
    {
        public static MauiApp CreateMauiApp()
        {
            PlatformInfo.SetPlatform(MapToCorePlatform(DeviceInfo.Platform));

            var builder = MauiApp.CreateBuilder();
            builder
                .UseMauiApp<App>()
                .ConfigureFonts(fonts =>
                {
                    fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                });

            builder.Services.AddMauiBlazorWebView();

            // Workspace (M0): project store + app settings (file-based, local-first).
            // Dev uses <repo>/data (never touches real user data); packaged uses %AppData%.
            var repoRoot = WorkspacePaths.FindRepositoryRoot(AppContext.BaseDirectory);
            var workspaceRoot = repoRoot is not null
                ? WorkspacePaths.GetDevRoot(repoRoot)
                : WorkspacePaths.GetDefaultRoot();
            var settingsPath = repoRoot is not null
                ? Path.Combine(repoRoot, "data", "settings.json")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CreatorFlow", "settings.json");

            builder.Services.AddSingleton(new ProjectStore(workspaceRoot));
            builder.Services.AddPluginHostServices();
            builder.Services.AddSingleton(AppSettings.LoadOrDefault(settingsPath));
            builder.Services.AddSingleton<McpServerSettingsStore>();
            builder.Services.AddSingleton<McpServerHost>();
            builder.Services.AddSingleton<McpConfigurationStore>();
            builder.Services.AddSingleton<McpServerSettingsCoordinator>();
            builder.Services.AddSingleton<McpConnectionManager>();
            builder.Services.AddSingleton<McpToolGateway>();

            // AI agent (M2): OpenAI-compatible local LLM client (Unsloth/LM Studio/Ollama).
            builder.Services.AddSingleton(sp => LlmClientFactory.Create(sp.GetRequiredService<AppSettings>()));
            builder.Services.AddSingleton<AutomationManager>();
            builder.Services.AddSingleton<McpShutdownCoordinator>();

#if DEBUG
    		builder.Services.AddBlazorWebViewDeveloperTools();
    		builder.Logging.AddDebug();
#endif

            var app = builder.Build();
            app.Services.GetRequiredService<PluginHostLifecycle>()
                .StartAsync()
                .GetAwaiter()
                .GetResult();
            var mcpServer = app.Services.GetRequiredService<McpServerHost>();
            var shutdown = app.Services.GetRequiredService<McpShutdownCoordinator>();
            var pluginCatalog = app.Services.GetRequiredService<PluginCatalog>();
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try { mcpServer.StopAsync().GetAwaiter().GetResult(); }
                catch { /* Best effort: shared-client cleanup must still run. */ }
                shutdown.ShutdownAtProcessExit();
                try
                {
                    using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    PluginHostLifecycle.CleanupAsync(pluginCatalog, cleanupTimeout.Token)
                        .GetAwaiter()
                        .GetResult();
                }
                catch { /* Pending unload is reported by the catalog, not treated as a shutdown fault. */ }
            };
            return app;
        }

        // .NET 10: DevicePlatform is a struct with static properties (no longer an enum),
        // and Windows is reported as WinUI.
        private static HostPlatform MapToCorePlatform(DevicePlatform platform) => platform switch
        {
            _ when platform == DevicePlatform.Android => HostPlatform.Android,
            _ when platform == DevicePlatform.iOS => HostPlatform.Ios,
            _ when platform == DevicePlatform.MacCatalyst => HostPlatform.MacCatalyst,
            _ when platform == DevicePlatform.WinUI => HostPlatform.Windows,
            _ => throw new NotSupportedException($"PlatformInfo does not support '{platform}'.")
        };
    }
}
