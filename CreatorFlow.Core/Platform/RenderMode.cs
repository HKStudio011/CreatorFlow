namespace CreatorFlow.Core.Platform;

/// <summary>
/// Render mode values for Blazor pages. Core stays framework-agnostic; the UI layer maps these
/// to Microsoft.AspNetCore.Components.RenderMode (see RenderModeMapper).
/// </summary>
public enum RenderMode
{
    Server,
    WebAssembly,
    Auto
}
