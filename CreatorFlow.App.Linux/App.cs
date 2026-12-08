using CreatorFlow.Core.Mcp;
using Microsoft.Maui.Controls;

namespace CreatorFlow.App.Linux;

/// <summary>
/// Application shell of the Linux head — minimal mirror of
/// <c>CreatorFlow.App.App</c> (host-owned shell, intentional duplication).
/// </summary>
public class App : Application
{
    private readonly McpShutdownCoordinator _shutdown;

    /// <summary>Creates the shell with its host-owned shutdown coordinator.</summary>
    public App(McpShutdownCoordinator shutdown)
    {
        _shutdown = shutdown;
    }

    /// <summary>Creates the main window hosting <see cref="MainPage"/>.</summary>
    protected override Window CreateWindow(IActivationState? activationState)
    {
        // Explicit initial size: on the GTK backend an unsized window can be
        // allocated 1x1 (observed on WSLg); Width/Height request the real size.
        var window = new Window(new MainPage())
        {
            Title = "CreatorFlow",
            Width = 1280,
            Height = 800,
        };
        window.Destroying += OnWindowDestroying;
        return window;
    }

    private async void OnWindowDestroying(object? sender, EventArgs e)
    {
        try
        {
            await _shutdown.ShutdownAsync();
        }
        catch
        {
            // The process-exit backstop observes the same bounded shutdown task.
        }
    }
}
