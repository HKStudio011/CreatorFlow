# PlatformInfo — Design (short)

Date: 2026-11-28 · Status: shape decided by user in conversation, implemented same day.

## Intent

Core exposes which host platform the app runs on so UI can design per-platform UI and Core can
choose platform-specific libraries. It also yields the Blazor render mode for pages (null on MAUI).

## Design (as specified by user)

- **Static class `PlatformInfo` in Core — no interface** (model is tiny; host sets it once at startup).
- Enums: `PlatformGroup { Maui, Blazor }`, unified `HostPlatform { Android, Ios, MacCatalyst, Windows, Linux,
  Server, WebAssembly }` (MAUI hosts + Blazor hosts in one enum; named HostPlatform because
  Microsoft.Maui.ApplicationModel.Platform already exists), `RenderMode { Server, WebAssembly, Auto }`.
- `HostPlatform? Platform` property of the unified enum; consumers switch on it.
- `SetPlatform(HostPlatform)`: derives `Group` from the platform value (Android…Linux → Maui,
  Server/WebAssembly → Blazor) and stores `Platform`. Web host registration is deferred — only the
  MAUI host exists today.
- Render mode: page authors declare intent (`RenderMode { Server, WebAssembly, Auto }`); the service
  applies the platform gate via `PlatformInfo.ResolveRenderMode(intent)` → null on MAUI (pages render
  in the WebView), intent passed through on Blazor web hosts. Which intent a page uses is a per-page
  decision because a Blazor Web App runs server and WebAssembly together. UI exposes
  `PlatformRenderModes.{Server,WebAssembly,Auto}` → `IComponentRenderMode?` for `@rendermode`.

## Builder calls (flagged)

- Named it `PlatformInfo` (user wrote "PlashformInfor").
- Core keeps its own `RenderMode` enum (no ASP.NET dependency); UI provides
  `PlatformRenderModes.{Server,WebAssembly,Auto}` returning the .NET 10 `IComponentRenderMode?`
  (pre-built instances from `Microsoft.AspNetCore.Components.Web.RenderMode`) for `@rendermode`.
- `MauiProgram.CreateMauiApp()` calls `PlatformInfo.SetPlatform(...)` from `DeviceInfo.Platform`.
  .NET 10 note: `DevicePlatform` is a struct with static properties (not an enum) and Windows is
  reported as `WinUI`; unmapped values → NotSupportedException.
- Home page shows Group/Platform/RenderMode as a live check of the wiring.
- Unit tests cover: Group/Platform registration, ResolveRenderMode null on MAUI, intent pass-through
  on Blazor hosts, re-registration follows the latest call.

## Non-goals

No delegate/strategy dispatch registry (revisit when a concrete use case exists). No Tizen/Browser
platforms yet. No custom IComponentRenderMode subclass — .NET 10 renderers dispatch on the built-in
mode types, so we pass through pre-built instances instead of inventing new ones. Future Blazor web
hosts call `SetPlatform(HostPlatform.Server / HostPlatform.WebAssembly)` from their own Program.cs
(deferred).
