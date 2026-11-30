using Microsoft.Maui.Controls;

namespace CreatorFlow.App.Linux;

/// <summary>
/// Application shell of the Linux head — minimal mirror of
/// <c>CreatorFlow.App.App</c> (host-owned shell, intentional duplication).
/// </summary>
public class App : Application
{
    /// <summary>Creates the main window hosting <see cref="MainPage"/>.</summary>
    protected override Window CreateWindow(IActivationState? activationState)
    {
        // Explicit initial size: on the GTK backend an unsized window can be
        // allocated 1x1 (observed on WSLg); Width/Height request the real size.
        return new Window(new MainPage())
        {
            Title = "CreatorFlow",
            Width = 1280,
            Height = 800,
        };
    }
}
