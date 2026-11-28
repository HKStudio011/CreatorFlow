using CreatorFlow.Core.Platform;
using IComponentRenderMode = Microsoft.AspNetCore.Components.IComponentRenderMode;
// .NET 10: pre-built render mode instances live in a static class in the Web namespace.
using BlazorRenderMode = Microsoft.AspNetCore.Components.Web.RenderMode;

namespace CreatorFlow.UI;

/// <summary>
/// Platform-aware render modes for shared pages — use these in @rendermode instead of the raw
/// Blazor instances. On MAUI (Blazor Hybrid) they all resolve to null because pages render inside
/// the WebView; on Blazor web hosts they pass the declared intent through as the real mode.
/// </summary>
public static class PlatformRenderModes
{
    public static IComponentRenderMode? Server => ToBlazor(PlatformInfo.ResolveRenderMode(RenderMode.Server));

    public static IComponentRenderMode? WebAssembly => ToBlazor(PlatformInfo.ResolveRenderMode(RenderMode.WebAssembly));

    public static IComponentRenderMode? Auto => ToBlazor(PlatformInfo.ResolveRenderMode(RenderMode.Auto));

    private static IComponentRenderMode? ToBlazor(RenderMode? mode) => mode switch
    {
        RenderMode.Server => BlazorRenderMode.InteractiveServer,
        RenderMode.WebAssembly => BlazorRenderMode.InteractiveWebAssembly,
        RenderMode.Auto => BlazorRenderMode.InteractiveAuto,
        _ => null
    };
}
