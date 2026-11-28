namespace CreatorFlow.Core.Platform;

/// <summary>
/// All supported host platforms in one enum: MAUI hosts (Android…Linux) and Blazor web hosts
/// (Server, WebAssembly). See <see cref="PlatformGroup"/> for the group each value belongs to.
/// Named HostPlatform (not Platform) because Microsoft.Maui.ApplicationModel.Platform already
/// exists and is implicitly imported in every MAUI project.
/// </summary>
public enum HostPlatform
{
    // MAUI
    Android,
    Ios,
    MacCatalyst,
    Windows,
    Linux,

    // Blazor
    Server,
    WebAssembly
}
