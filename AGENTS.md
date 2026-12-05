# AGENTS.md — CreatorFlow

## Ngôn ngữ
- Giao tiếp, plan, tài liệu: **tiếng Việt**.
- Code: identifier tiếng Anh; public API có XML doc comment (giữ style code hiện tại).

## Kiến trúc — `CreatorFlow.slnx` (.NET 10)
Reference một chiều, không đảo ngược:

- **CreatorFlow.App** — MAUI Blazor Hybrid host. Build local dùng TFM `net10.0-windows10.0.19041.0`. `MauiProgram.CreateMauiApp()` gọi `PlatformInfo.SetPlatform(...)` trước tiên.
- **CreatorFlow.App.Linux** — Linux head (GTK4 + WebKitGTK, net10.0 thuần, Razor SDK). Mirror tối thiểu của App: `PlatformInfo.SetPlatform(HostPlatform.Linux)` trực tiếp (không Essentials/DeviceInfo). Chi tiết mục **Linux target** bên dưới.
- **CreatorFlow.UI** — Razor class library: toàn bộ components + `vite-project/` (Vite 8 + TS + Tailwind v4 → build ra `CreatorFlow.UI/wwwroot/build/assets/`).
- **CreatorFlow.Core** — business logic, net10 thuần, **không được reference MAUI/ASP.NET**.
- **CreatorFlow.Test** — xunit v3 trên MTP, reference Core.

## Lệnh
| Việc | Lệnh |
|---|---|
| Build app (Windows) | `dotnet build CreatorFlow.App/CreatorFlow.App.csproj -f net10.0-windows10.0.19041.0` |
| Build head Linux (compile check trên Windows) | `dotnet build CreatorFlow.App.Linux/CreatorFlow.App.Linux.csproj` |
| Chạy app trên Linux (WSLg) | `bash CreatorFlow.App.Linux/run-wslg.sh` (trong WSL, từ repo root) |
| Chạy test | `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj` |
| Build frontend | `cd CreatorFlow.UI/vite-project && npm install && npm run build` |
| Watch frontend | `npm run watch` (rebuild khi `.razor`/`.ts`/`.css` đổi) |

**Thứ tự bắt buộc:** `npm run build` **trước** `dotnet build` app — manifest static web assets được sinh lúc restore/build .NET; vite emit file mới mà obj cache cũ thì asset không xuất hiện trong output. Khắc phục: xóa `CreatorFlow.UI/obj/Debug` + `CreatorFlow.App/obj` rồi build lại.

**Test:** bắt buộc cờ `--project` (MTP mode qua `global.json`). `dotnet test <file.csproj>` thường sẽ lỗi "VSTest no longer supported".

## Linux target — MAUI GTK4 head (experimental)

- **Backend:** `Microsoft.Maui.Platforms.Linux.Gtk4` + `.BlazorWebView`, **pin `0.1.0-preview.16.26575.3`** (dotnet/maui-labs, experimental — upgrade = re-verify toàn bộ). Không có TFM `-linux` → head project riêng theo pattern docs MS. **Không** `UseMaui=true`, **không** workload MAUI, **không** Essentials, **không** DevTools package.
- **Đăng ký:** `UseMauiAppLinuxGtk4<App>()` + `builder.Services.AddLinuxGtk4BlazorWebView()` — **không phải** `AddMauiBlazorWebView().UsePlatformHandler<...>()` như README cũ (source template mới là chuẩn).
- **Shell viết bằng C#** (`App.cs`, `MainPage.cs`), không XAML — theo template CI-verified. Window set `Width/Height` tường minh (1280×800).
- **Host page một nguồn:** target `SyncHostPage` auto-copy `CreatorFlow.App/wwwroot/index.html` sang head lúc build. **Đừng** đổi lại thành `Content Link` — loader WebKitGTK cần file vật lý (crash `DirectoryNotFoundException`).
- **`StaticWebAssetBasePath=/`** bắt buộc — nếu không, wwwroot của head bị đẩy vào `_content/CreatorFlow.App.Linux/` và host page 404.
- **Setup WSL Kali (lần đầu):**
  ```bash
  sudo apt update && sudo apt install -y libgtk-4-dev libwebkitgtk-6.0-dev gobject-introspection libgirepository1.0-dev gir1.2-gtk-4.0 gir1.2-webkit-6.0 pkg-config libicu-dev
  curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0   # ~/.dotnet
  ```
- **Prerequisite frontend (bắt buộc trước khi chạy):** `CreatorFlow.UI/wwwroot/build/` bị gitignore → checkout sạch **không có** `main.js`/`styles.css` (app sẽ trần style). Cần **Node.js/npm** — build trên Windows host cũng được khi chạy repo qua `/mnt/<drive>/...`:
  ```bash
  cd CreatorFlow.UI/vite-project && npm ci && npm run build
  ```
  `run-wslg.sh` có fail-fast nếu 2 asset này thiếu. Nếu build xong mà WebView vẫn thiếu asset → xóa `CreatorFlow.UI/obj/Debug` + `CreatorFlow.App.Linux/obj` rồi build lại (static web asset manifest cache).
- **`obj/` không dùng chung được giữa Windows và WSL:** static-web-assets manifest chứa **đường dẫn tuyệt đối theo OS**. Build xong trên Windows rồi chạy WSL với `--no-build` sẽ crash `ArgumentException: The path must be absolute` → luôn để `dotnet run` build lại trên Linux (script mặc định vậy), và build lại trên Windows khi quay về.
- **Chạy trên WSLg:** `bash CreatorFlow.App.Linux/run-wslg.sh`. Script đã set sẵn env bắt buộc:
  - `GDK_BACKEND=wayland` — **X11 trên WSLg cho cửa sổ 1×1 px** (tái hiện cả trên template official → vấn đề môi trường, không phải app).
  - `DISPLAY=:0`, `WAYLAND_DISPLAY=wayland-0`, `XDG_RUNTIME_DIR=/mnt/wslg/runtime-dir`, `PULSE_SERVER=/mnt/wslg/PulseServer` — shell WSL non-login không tự có.
  - `GSK_RENDERER=cairo` — `/dev/dri` permission denied → không GPU; EGL/Vulkan warnings là **bình thường, bỏ qua**.
  - `dbus-run-session` — WSL không có D-Bus session mặc định.
- **Evidence/verify:** cửa sổ hiện trên desktop Windows với title `CreatorFlow (kali-linux)`. X11 `XGetImage` trên WSLg luôn `BadMatch` → chụp từ phía Windows (`CopyFromScreen` theo window rect). Kết quả mẫu: `specs/001-linux-gtk4-target/evidence/`.

## Gotchas .NET 10 (đã debug, đừng lặp lại)
- MAUI: `DevicePlatform` là struct với static properties (không còn enum); Windows báo là `WinUI`; không có `Linux`. So sánh bằng `==`, không dùng switch constant.
- Blazor: render mode = `IComponentRenderMode`; instance có sẵn trong static class `Microsoft.AspNetCore.Components.Web.RenderMode` (`InteractiveServer` / `InteractiveWebAssembly` / `InteractiveAuto`).
- Enum `CreatorFlow.Core.Platform.RenderMode` **trùng tên** class trên — các file .razor đã có alias global trong `Components/_Imports.razor`, đừng xóa dòng đó.
- RCL assets trong WebView serve dưới `_content/CreatorFlow.UI/...`; scoped CSS bundle nằm ở root: `CreatorFlow.UI.styles.css` (xem `CreatorFlow.App/wwwroot/index.html`).

## Platform & render mode — đọc spec trước khi sửa
- `PlatformInfo` (Core) là static class **cố ý không interface**. Tên `HostPlatform` (thay vì `Platform`) vì `Microsoft.Maui.ApplicationModel.Platform` đã tồn tại.
- Trang dùng `@rendermode "@PlatformRenderModes.Auto"` (UI): MAUI → `null`, web → pass-through intent. Không tự chế class kế thừa `IComponentRenderMode` — renderer .NET 10 chỉ nhận các type có sẵn.
- Spec: `docs/superpowers/specs/2026-11-28-platforminfo-design.md`.

## Workflow — Spec Kit + Superpowers (quy trình duy nhất)
Sử dụng **Spec Kit** và **Superpowers** như một quy trình duy nhất:

- **Spec Kit** quản lý spec, technical plan, tasks và acceptance criteria, đồng thời là nguồn sự thật của dự án.
- **Superpowers** phụ trách brainstorming, thiết kế, TDD, triển khai, delegation, review và verification dựa trên artifact của Spec Kit.
- Không tạo plan hoặc task list trùng lặp. Nếu phạm vi thay đổi, cập nhật Spec Kit trước khi tiếp tục.
- Design doc ngắn từ brainstorming (Superpowers) phải được gộp vào spec của Spec Kit với feature đi theo quy trình — không giữ hai bản song song. Các design doc có sẵn trong `docs/superpowers/specs/` là hồ sơ giai đoạn bootstrap.

Quy trình mặc định:

**CodeGraph khảo sát → Superpowers brainstorming → Spec Kit lập spec/plan/tasks → Superpowers triển khai → test/OCR Delegate review/security-audit → Spec Kit convergence.**

- **Branch/worktree:** Có thể tạo branch nhưng **không tạo worktree trừ khi được yêu cầu**.

Sử dụng **CodeGraph**, **OCR Delegate**, **security-audit**, **frontend-design** và **Visual Companion** khi nhiệm vụ yêu cầu, đặc biệt trong giai đoạn lập kế hoạch và review.

Chỉ đánh dấu hoàn thành khi implementation đáp ứng spec, acceptance criteria và đã được kiểm thử hoặc xác minh.

## Tools
- **Superpowers** (plugin) — process skills: brainstorming, thiết kế, TDD, triển khai, delegation, review, verification.
- **Spec Kit** (command của OpenCode) — quản lý spec/plan/tasks/acceptance criteria; nguồn sự thật duy nhất của dự án.
- **CodeGraph** (MCP) — khảo sát code trước khi grep/read; repo đã có index `.codegraph/`. Code đổi lớn thì re-index bằng `codegraph init` (hỏi user trước).
- **OCR Delegate** (OpenCodeReview) — delegate các task review code.
- **security-audit** (skill) — audit bảo mật khi nhiệm vụ yêu cầu.
- **frontend-design** (skill) — định hướng thẩm mỹ/UI khi build hoặc thay đổi giao diện.
- **Visual Companion** (thuộc brainstorming, Superpowers) — tab browser cho mockup/diagram; chỉ offer khi có quyết định trực quan cần xem.
