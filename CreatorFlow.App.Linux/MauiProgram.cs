using CreatorFlow.Core.Platform;
using CreatorFlow.Core.Workspace;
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

        var appRoot = WorkspacePaths.FindAppRoot(AppContext.BaseDirectory);
        builder.Services.AddSingleton(new WorkspaceService(WorkspacePaths.ResolveWorkspacesRoot(appRoot)));
        var settings = new SettingsService(WorkspacePaths.ResolveSettingsPath(appRoot));
        settings.Load().GetAwaiter().GetResult();
        builder.Services.AddSingleton(settings);

        return builder.Build();
    }
}
