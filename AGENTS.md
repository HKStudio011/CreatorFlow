# AGENTS.md — CreatorFlow

## Ngôn ngữ
- Giao tiếp, plan, tài liệu: **tiếng Việt**.
- Code: identifier tiếng Anh; public API có XML doc comment (giữ style code hiện tại).

## Kiến trúc — `CreatorFlow.slnx` (.NET 10)
Reference một chiều, không đảo ngược:

- **CreatorFlow.App** — MAUI Blazor Hybrid host. Build local dùng TFM `net10.0-windows10.0.19041.0`. `MauiProgram.CreateMauiApp()` gọi `PlatformInfo.SetPlatform(...)` trước tiên.
- **CreatorFlow.UI** — Razor class library: toàn bộ components + `vite-project/` (Vite 8 + TS + Tailwind v4 → build ra `CreatorFlow.UI/wwwroot/build/assets/`).
- **CreatorFlow.Core** — business logic, net10 thuần, **không được reference MAUI/ASP.NET**.
- **CreatorFlow.Test** — xunit v3 trên MTP, reference Core.

## Lệnh
| Việc | Lệnh |
|---|---|
| Build app (Windows) | `dotnet build CreatorFlow.App/CreatorFlow.App.csproj -f net10.0-windows10.0.19041.0` |
| Chạy test | `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj` |
| Build frontend | `cd CreatorFlow.UI/vite-project && npm install && npm run build` |
| Watch frontend | `npm run watch` (rebuild khi `.razor`/`.ts`/`.css` đổi) |

**Thứ tự bắt buộc:** `npm run build` **trước** `dotnet build` app — manifest static web assets được sinh lúc restore/build .NET; vite emit file mới mà obj cache cũ thì asset không xuất hiện trong output. Khắc phục: xóa `CreatorFlow.UI/obj/Debug` + `CreatorFlow.App/obj` rồi build lại.

**Test:** bắt buộc cờ `--project` (MTP mode qua `global.json`). `dotnet test <file.csproj>` thường sẽ lỗi "VSTest no longer supported".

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

**CodeGraph khảo sát → Superpowers brainstorming → Spec Kit lập spec/plan/tasks → Superpowers triển khai → test/review → Spec Kit convergence.**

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
