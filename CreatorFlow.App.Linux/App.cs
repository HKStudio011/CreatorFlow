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
        return new Window(new MainPage()) { Title = "CreatorFlow" };
    }
}
