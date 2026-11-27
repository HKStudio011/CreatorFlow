# CreatorFlow Skeleton — Design (short)

Date: 2026-11-28 · Status: approved in conversation (approach picked by user)

## Intent

CreatorFlow is a new project bootstrapped from a half-finished template. Goal of this step:
make the solution build and run with the intended architecture — MAUI Blazor Hybrid app,
Vite/Tailwind front-end pipeline, Core business-logic layer, xunit v3 (MTP) tests.

## Architecture (agreed)

```
CreatorFlow.App (MAUI) ──ref──▶ CreatorFlow.UI ──ref──▶ CreatorFlow.Core
CreatorFlow.Test (xunit v3 / MTP) ──ref──▶ CreatorFlow.Core
```

- **App** — MAUI shell, `BlazorWebView` host page. TFMs: android/ios/maccatalyst/windows.
- **UI** — Razor class library: all Blazor components + `vite-project` (TypeScript + Tailwind v4 → `wwwroot/build/assets/`).
- **Core** — plain net10.0 class library for business logic (empty for now).
- **Test** — xunit v3 on Microsoft Test Platform, references Core.

## Approaches considered

1. **Fix the UI RCL to own its namespace** (`CreatorFlow.UI`), point `Router` at the UI
   assembly, wire vite output into the host page, clean test csproj to xunit.v3 only. → **Chosen**:
   matches the intended architecture, minimal diff.
2. Keep `CreatorFlow.App` namespace inside the UI project via RootNamespace override — rejected:
   confusing, still leaves a dead reference to `MauiProgram`.
3. Merge UI back into the App project (stock MAUI template layout) — rejected: user wants the split.

## Changes

1. **UI namespaces** — `_Imports.razor`: `@using CreatorFlow.UI*`; `Routes.razor`:
   `AppAssembly="typeof(Routes).Assembly"`; `MainPage.xaml`: `clr-namespace:CreatorFlow.UI.Components`.
2. **Front-end pipeline** — host page loads vite output (`build/assets/styles.css` + `main.js`)
   and the UI scoped-CSS bundle (`CreatorFlow.UI.styles.css`); Bootstrap and template `app.css`
   removed (their 3 still-needed rules — `#blazor-error-ui`, `.blazor-error-boundary`,
   `.status-bar-safe-area` — move into the vite CSS). Vite config fixed to emit a self-contained
   IIFE bundle (lib-mode ESM with external deps cannot load in the WebView).
3. **Tests** — drop `xunit` 2.9 + v2 runner from csproj, keep `xunit.v3`; add one smoke test so
   `dotnet test` verifies the pipeline.

## Builder calls (flagged, not user-decided)

- Renamed leftover `dmftTheme` / `meta[name=dmft-theme]` in `main.ts` → `appTheme` / `app-theme`
  (naming left over from an older project this template was copied from).
- Exposed bundled jQuery as `window.$` / `window.jQuery` in `main.ts`.
- Deleted unused `wwwroot/lib/bootstrap` and `wwwroot/app.css` from the App project.

## Non-goals

No features yet: Core stays empty; Home/Counter/Weather pages and the sidebar layout remain
placeholders to be replaced when real features are added. No git repo initialized.
