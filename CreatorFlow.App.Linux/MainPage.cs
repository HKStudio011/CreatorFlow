using CreatorFlow.UI.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.WebView;
using Microsoft.AspNetCore.Components.WebView.Maui;

namespace CreatorFlow.App.Linux;

/// <summary>
/// Main page of the Linux head: hosts the shared Blazor UI
/// (<c>CreatorFlow.UI</c>) in a GTK WebKitGTK view — code-built mirror of
/// <c>CreatorFlow.App.MainPage</c> (research R6 C# fallback).
/// </summary>
public class MainPage : ContentPage
{
    /// <summary>Builds the BlazorWebView shell pointing at the shared host page.</summary>
    public MainPage()
    {
        var blazorWebView = new BlazorWebView
        {
            HostPage = "wwwroot/index.html",
        };

        blazorWebView.RootComponents.Add(new RootComponent
        {
            Selector = "#app",
            ComponentType = typeof(Routes),
        });

        Content = blazorWebView;
    }
}
