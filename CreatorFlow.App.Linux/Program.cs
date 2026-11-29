using Microsoft.Maui.Hosting;
using Microsoft.Maui.Platforms.Linux.Gtk4.Platform;

namespace CreatorFlow.App.Linux;

/// <summary>
/// Entry point of the Linux (GTK4) head. Mirrors the platform entry points of
/// the other heads: creates the MAUI app and runs the GTK main loop.
/// </summary>
public class Program : GtkMauiApplication
{
    /// <summary>Creates the shared MAUI application via <see cref="MauiProgram"/>.</summary>
    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

    /// <summary>Application entry point.</summary>
    public static void Main(string[] args)
    {
        var app = new Program();
        app.Run(args);
    }
}
