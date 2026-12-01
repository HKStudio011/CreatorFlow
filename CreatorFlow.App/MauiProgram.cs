using CreatorFlow.Core.Platform;
using CreatorFlow.Core.Workspace;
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

            var appRoot = WorkspacePaths.FindAppRoot(AppContext.BaseDirectory);
            builder.Services.AddSingleton(new WorkspaceService(WorkspacePaths.ResolveWorkspacesRoot(appRoot)));
            var settings = new SettingsService(WorkspacePaths.ResolveSettingsPath(appRoot));
            settings.Load().GetAwaiter().GetResult();
            builder.Services.AddSingleton(settings);

#if DEBUG
    		builder.Services.AddBlazorWebViewDeveloperTools();
    		builder.Logging.AddDebug();
#endif

            return builder.Build();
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
