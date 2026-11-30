# Implementation Plan: Linux Desktop Target (MAUI GTK4 Head + BlazorWebView)

**Branch**: `001-linux-gtk4-target` | **Date**: 2026-11-29 | **Spec**: [spec.md](./spec.md)

**Input**: Feature specification from `/specs/001-linux-gtk4-target/spec.md`

## Summary

Thêm target Linux cho CreatorFlow bằng **Linux head project mới** `CreatorFlow.App.Linux` (net10.0 thuần) theo pattern "Linux head project" của docs Microsoft, dùng backend MAUI GTK4 experimental (`Microsoft.Maui.Platforms.Linux.Gtk4` + `.BlazorWebView`, pin `0.1.0-preview.16.26575.3`) để render Blazor trong cửa sổ GTK4 qua WebKitGTK 6.x. Head tham chiếu `CreatorFlow.UI` + `CreatorFlow.Core` (one-way ref giữ nguyên), tự set `PlatformInfo.SetPlatform(HostPlatform.Linux)`; `CreatorFlow.App` đóng băng. Core chỉ thêm test (production code không đổi). Verify: build compile Windows (spike đầu) + chạy thật trên WSL2 Kali/WSLg với **screenshot bắt buộc**.

> Design doc brainstorming (`docs/superpowers/specs/2026-11-29-linux-gtk4-host-design.md`) đã được **gộp vào artifacts Spec Kit** (plan + research + quickstart) theo AGENTS.md — không giữ hai bản song song.

## Technical Context

**Language/Version**: C# / .NET 10 — head mới target `net10.0` thuần; các target hiện có giữ nguyên (`net10.0-android;net10.0-ios;net10.0-maccatalyst;net10.0-windows10.0.19041.0`).

**Primary Dependencies**: `Microsoft.Maui.Platforms.Linux.Gtk4` + `Microsoft.Maui.Platforms.Linux.Gtk4.BlazorWebView` `0.1.0-preview.16.26575.3` (kéo transitively `Microsoft.Maui.Controls >= 10.0.41`, `GirCore.Gtk-4.0`, `GirCore.WebKit-6.0` ≥ 0.8.1); ProjectReference → `CreatorFlow.UI` (net10.0) → `CreatorFlow.Core` (net10.0). **Không** bật `.Essentials`, **không** DevFlow agent, **không** `UseMaui=true`/workload MAUI.

**Storage**: N/A — không có dữ liệu mới.

**Testing**: xunit v3 trên MTP — `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj` (thêm test Linux mapping). Runtime verify Linux = screenshot evidence (log không thay thế).

**Target Platform**: Linux desktop — GTK 4.12+, WebKitGTK 6.x (system packages). Môi trường verify: **WSL2 Kali + WSLg** (chính), Ubuntu qua XPipe/SSH (dự phòng). Không có TFM linux → portable `net10.0`.

**Project Type**: desktop-app (MAUI Blazor Hybrid multi-host; host mới = native glue).

**Performance Goals**: app khởi động → Home page render ≤ 10s trên reference machine; setup theo tài liệu ≤ 10 phút (SC-001). Không có throughput requirement.

**Constraints**: (1) pin version preview, upgrade = re-verify; (2) `CreatorFlow.App` đóng băng — không sửa file App; (3) one-way reference `App.Linux → UI → Core`; (4) backend experimental → ngưỡng fallback Photino = template official render được nhưng app mình không sau tối đa 2 iteration, chuyển do user phê duyệt; (5) evidence = screenshot bắt buộc; (6) docs tiếng Việt.

**Scale/Scope**: 1 project mới (~6 file), +1 file test, +mục AGENTS.md, +artifact specs/. 0 thay đổi production ở Core/App/UI.

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

> **Lưu ý**: `.specify/memory/constitution.md` hiện là template placeholder chưa ratified — chưa có principle chính thức. Gate dưới đây áp dụng **nguyên tắc thực hành từ AGENTS.md** (tài liệu quản trị hiện hành của repo) làm de-facto constitution. Đề xuất: chạy `/speckit.constitution` sau feature này để ratified.

| Gate | Yêu cầu (AGENTS.md) | Đánh giá |
|------|---------------------|----------|
| G1 — Tham chiếu một chiều | `App → UI → Core`, không đảo ngược; Core không ref MAUI/ASP.NET | ✅ Head mới chỉ ref UI + Core; Core không đổi |
| G2 — Core sạch | Core = net10 thuần, logic test được | ✅ Không sửa production Core; chỉ thêm test |
| G3 — Ngôn ngữ | Docs/plan/spec tiếng Việt; code identifier Anh + XML doc | ✅ Spec/plan/research viết tiếng Việt |
| G4 — Test gate | Hoàn thành khi test pass + đã kiểm thử | ✅ AC yêu cầu toàn suite pass + screenshot runtime |
| G5 — Một nguồn plan duy nhất | Không plan/task trùng lặp; Spec Kit là nguồn sự thật | ✅ Plan duy nhất ở đây; design doc đã gộp |
| G6 — Thứ tự build | `npm run build` trước `dotnet build` khi đụng frontend | ✅ Không đụng frontend/vite trong feature này |

**Kết quả Phase 0 gate**: PASS (0 violations) → proceed Phase 0.
**Re-check sau Phase 1**: PASS (0 violations — design không thêm dependency mới ngoài đã nêu, không đụng G1–G6).

## Project Structure

### Documentation (this feature)

```text
specs/001-linux-gtk4-target/
├── plan.md              # This file (/speckit.plan command output)
├── research.md          # Phase 0 output
├── data-model.md        # Phase 1 output
├── quickstart.md        # Phase 1 output
├── contracts/           # Phase 1 output
│   └── host-platform-contract.md
├── checklists/
│   └── requirements.md  # (/speckit.specify output)
├── spec.md              # (/speckit.specify output)
└── tasks.md             # Phase 2 output (/speckit.tasks command - NOT created by /speckit.plan)
```

### Source Code (repository root)

```text
CreatorFlow.App.Linux/                    ← MỚI (net10.0, Sdk=Razor, OutputType=Exe)
├── CreatorFlow.App.Linux.csproj          ← packages GTK4 pin preview.16; StaticWebAssetBasePath=/;
│                                           SyncHostPage (auto-copy host page từ App)
├── Program.cs                            ← entry: class Program : GtkMauiApplication
├── MauiProgram.cs                        ← UseMauiAppLinuxGtk4<App>() + AddLinuxGtk4BlazorWebView
│                                           + SetPlatform(Linux)
├── App.cs / MainPage.cs                  ← shell C# (không XAML — theo template; Width/Height tường minh)
├── wwwroot/index.html                    ← auto-copy từ CreatorFlow.App lúc build (single source)
└── run-wslg.sh                           ← chạy trên WSLg (wayland + cairo + dbus + env đầy đủ)

CreatorFlow.Test/
└── PlatformInfoTests.cs                  ← + case SetPlatform(HostPlatform.Linux)

CreatorFlow.slnx                          ← + CreatorFlow.App.Linux
AGENTS.md                                 ← + mục Linux: setup, build, run, env fallback, gotchas
docs/superpowers/specs/
└── 2026-11-29-linux-gtk4-host-design.md  ← sẽ xóa sau khi đã gộp hoàn toàn (anti song song)
```

**Structure Decision**: Head project riêng (pattern docs Microsoft "Linux head project") — chọn vì không có TFM `net10.0-linux`, `UseMaui=true`/workload không hỗ trợ TFM portable, và entry point GTK (`Main()`) xung đột với WinUI trong single project. Tham chiếu **trực tiếp UI + Core** (không qua `CreatorFlow.App` — TFM `net10.0` không consume được `net10.0-windows…`). Giữ nguyên toàn bộ layout hiện có.

## Complexity Tracking

> Không có violation cần justify — bảng Constitution Check ở trên PASS hoàn toàn (0 violations).
