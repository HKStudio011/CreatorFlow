# Contract: Host Platform & Blazor Host Page

**Feature**: 001-linux-gtk4-target | **Date**: 2026-11-29

Đây là **UI/interface contract** mà mỗi host (hiện có và tương lai) phải thoả mãn. Vi phạm = fail review/AC.

## C1 — Host registration contract (mỗi host)

Mỗi host process **MUST**:

1. Gọi `PlatformInfo.SetPlatform(<giá trị của mình>)` **một lần, trước khi build app / render trang đầu tiên**.
2. Với host MAUI-family (Windows/Android/iOS/Mac/**Linux**): giá trị mapping đúng → `Group = Maui`.
3. Host Linux **MUST** set `HostPlatform.Linux` trực tiếp (không phụ thuộc `DeviceInfo`/Essentials).

**Pass criteria**: test `PlatformInfoTests` cover đúng truth table (Linux → Maui, mọi intent → `null`); app runtime hiển thị đúng giá trị trên Home page.

## C2 — Render mode contract (mỗi trang Razor)

Trang Razor dùng `@rendermode "@PlatformRenderModes.{Server|WebAssembly|Auto}"` (hoặc `PlatformInfo.ResolveRenderMode(intent)` ở Core):

- Trên **mọi host MAUI** (kể cả Linux): kết quả = `null` → trang render nội bộ trong WebView, không có interactivity server/wasm.
- Trên web host (tương lai): intent pass-through.

**Pass criteria**: không trang nào tự chế class kế thừa `IComponentRenderMode`; Home page trên Linux hiển thị `null`.

## C3 — Host page contract (mỗi host BlazorWebView)

Mỗi host BlazorWebView **MUST** khai:

1. `HostPage` trỏ tới file chứa đúng `#app` div.
2. File host page có tag script/style tới `_content/CreatorFlow.UI/build/assets/*` (main.js, styles.css).
3. `RootComponent`: `Selector="#app"`, `ComponentType=Routes` (từ `CreatorFlow.UI`).

**Contract hiện tại**: nguồn duy nhất = `CreatorFlow.App/wwwroot/index.html`; head Linux link cùng file này (fallback copy — nếu copy, cả hai MUST giữ nội dung đồng nhất, diff check bằng review).

**Pass criteria**: trên Linux, Home page render Tailwind-styled (chứng minh assets + root component chạy đủ).

## C4 — Asset serving contract

- RCL assets phục vụ dưới `_content/CreatorFlow.UI/...` trên **cả hai** host (đến qua ProjectReference — không host nào tự bundle lại).
- Thứ tự build bất biến: `npm run build` (vite → `CreatorFlow.UI/wwwroot/build/assets/`) **trước** `dotnet build` (AGENTS.md).

## C5 — Test contract

- Core (logic thuần) **MUST** test được trên Windows — `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj`.
- Host Linux không có unit test riêng (native UI) → thay bằng **runtime evidence**: screenshot cửa sổ thật (AC/quickstart).
