using CreatorFlow.Core.Platform;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.FileHandlers;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Mcp;
using Microsoft.Maui.Hosting;
using Microsoft.Maui.Platforms.Linux.Gtk4.BlazorWebView;
using Microsoft.Maui.Platforms.Linux.Gtk4.Hosting;

namespace CreatorFlow.App.Linux;

/// <summary>
/// Builds the MAUI app for the Linux (GTK4) head. Registration follows the
/// official maui-linux-gtk4 template: GTK backend + Linux BlazorWebView
/// (WebKitGTK). Platform is registered directly — no Essentials/DeviceInfo.
/// </summary>
public static class MauiProgram
{
    /// <summary>Creates the MAUI application used by <see cref="Program"/>.</summary>
    public static MauiApp CreateMauiApp()
    {
        // Direct registration: the GTK backend reports DevicePlatform.Create("GTK"),
        // which does not map to HostPlatform.Linux (research R4).
        PlatformInfo.SetPlatform(HostPlatform.Linux);

        var builder = MauiApp
            .CreateBuilder()
            .UseMauiAppLinuxGtk4<App>();

        // Linux BlazorWebView registration (WebKitGTK) — template-authoritative.
        // No AddBlazorWebViewDeveloperTools: that package has no pure net10.0 asset.
        builder.Services.AddLinuxGtk4BlazorWebView();

        // Workspace (M0): same file-based services as the Windows host.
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

        // AI agent (M2): same OpenAI-compatible local LLM client as Windows.
        builder.Services.AddSingleton(sp => LlmClientFactory.Create(sp.GetRequiredService<AppSettings>()));
        builder.Services.AddSingleton<AutomationManager>();
        builder.Services.AddSingleton<McpShutdownCoordinator>();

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
}
