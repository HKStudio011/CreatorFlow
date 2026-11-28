namespace CreatorFlow.Core.Platform;

/// <summary>
/// Current host platform. Set once at app startup by the host (MAUI app or Blazor web host).
/// Static and interface-free on purpose: the model is tiny and a process has one host.
/// </summary>
public static class PlatformInfo
{
    public static PlatformGroup Group { get; private set; }

    /// <summary>The concrete platform, or null before the host calls <see cref="SetPlatform"/>.</summary>
    public static HostPlatform? Platform { get; private set; }

    public static void SetPlatform(HostPlatform platform)
    {
        Group = IsMaui(platform) ? PlatformGroup.Maui : PlatformGroup.Blazor;
        Platform = platform;
    }

    /// <summary>
    /// Resolves a page's render mode intent for this host. On MAUI (Blazor Hybrid) pages render
    /// inside the WebView, so every intent resolves to null (no @rendermode). On Blazor web hosts
    /// the intent passes through unchanged — choosing Server/WebAssembly/Auto is a per-page decision
    /// because a Blazor Web App runs server and WebAssembly together. The UI layer maps the result
    /// to IComponentRenderMode (see PlatformRenderModes).
    /// </summary>
    public static RenderMode? ResolveRenderMode(RenderMode intent) =>
        Group == PlatformGroup.Maui ? null : intent;

    private static bool IsMaui(HostPlatform platform) => platform switch
    {
        HostPlatform.Android or HostPlatform.Ios or HostPlatform.MacCatalyst or HostPlatform.Windows or HostPlatform.Linux => true,
        _ => false
    };
}
