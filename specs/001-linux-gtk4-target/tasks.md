# Tasks: Linux Desktop Target (MAUI GTK4 Head + BlazorWebView)

**Input**: Design documents from `/specs/001-linux-gtk4-target/`
**Prerequisites**: [plan.md](./plan.md), [spec.md](./spec.md), [research.md](./research.md), [data-model.md](./data-model.md), [contracts/](./contracts/), [quickstart.md](./quickstart.md)

**Tests**: Spec yêu cầu test (SC-002, FR-003) → test tasks bắt buộc. Runtime verify Linux = evidence screenshot (không phải unit test).

**Organization**: Tasks grouped by user story — US1 (P1, MVP), US2 (P2, regression), US3 (P3, docs/verify).

## Format: `[ID] [P?] [Story] Description`

> Heading `### Task N:` (1:1 với `Txxx`) thêm vào để dùng được bộ script executing-plans (task-brief yêu cầu); checkbox vẫn là tracking item.

---

## Phase 1: Setup (Shared Infrastructure)

**Purpose**: Scaffold project + vào solution

### Task 1: T001 Scaffold CreatorFlow.App.Linux

- [ ] T001 Tạo `CreatorFlow.App.Linux/` theo plan.md Structure: `CreatorFlow.App.Linux.csproj` (`Sdk="Microsoft.NET.Sdk.Razor"`, `TargetFramework=net10.0`, `OutputType=Exe`), PackageReference `Microsoft.Maui.Platforms.Linux.Gtk4` + `Microsoft.Maui.Platforms.Linux.Gtk4.BlazorWebView` pin `0.1.0-preview.16.26575.3`, ProjectReference `CreatorFlow.UI` + `CreatorFlow.Core`; **không** `UseMaui=true`, **không** workload

### Task 2: T002 Vào solution

- [ ] T002 Thêm `CreatorFlow.App.Linux` vào `CreatorFlow.slnx`

---

## Phase 2: Foundational (Blocking Prerequisites)

**Purpose**: Spike build Windows — lộ vấn đề `buildTransitive` targets của package GTK sớm (exit policy plan.md R8)

**⚠️ CRITICAL**: Không bắt đầu user story nào trước khi phase này xong

### Task 3: T003 Spike build Windows (AC1)

- [ ] T003 **Spike AC1**: `dotnet build CreatorFlow.App.Linux/CreatorFlow.App.Linux.csproj` trên Windows → 0 errors
  - Fail → áp exit policy research R8 (fix giữ trong slnx / tách solution riêng + ghi AGENTS.md), báo user nếu cần quyết định

**Checkpoint**: Build Windows xong → user story implementation bắt đầu

---

## Phase 3: User Story 1 - Chạy CreatorFlow trên Linux desktop (Priority: P1) 🎯 MVP

**Goal**: Cửa sổ GTK mở ra, Home page render đúng, `PlatformInfo` nhận Linux.

**Independent Test**: Trên Linux: `dotnet run --project CreatorFlow.App.Linux` → screenshot Home page.

### Task 4: T004 Test Linux mapping (RED trước)

> **NOTE**: Viết test TRƯỚC implementation, chạy thấy FAIL trước khi code head

- [ ] T004 [P] [US1] Thêm case `SetPlatform(HostPlatform.Linux)` vào `CreatorFlow.Test/PlatformInfoTests.cs` → assert `Group == PlatformGroup.Maui`, `Platform == Linux`, `ResolveRenderMode(RenderMode.Auto) == null` (chưa có head vẫn pass được — test Core thuần; đây là spec-lock cho FR-003, ghi rõ trong test)

### Task 5: T005 Program.cs entry point

- [ ] T005 [US1] `Program.cs` — entry point `class Program : GtkMauiApplication`, `Main()` theo docs Microsoft (namespace verify trên package thật — research Unknowns)

### Task 6: T006 MauiProgram.cs

- [ ] T006 [US1] `MauiProgram.cs` — `PlatformInfo.SetPlatform(HostPlatform.Linux)` + `MauiApp.CreateBuilder()` + `UseMauiAppLinuxGtk4<App>()` + `AddMauiBlazorWebView().UsePlatformHandler<BlazorWebViewHandler>()`; **không** `AddBlazorWebViewDeveloperTools`, **không** `.Essentials`

### Task 7: T007 App shell

- [ ] T007 [US1] `App.xaml`/`App.xaml.cs` — Application shell tối giản mirror `CreatorFlow.App` (`MainPage = new MainPage()`)

### Task 8: T008 MainPage + BlazorWebView

- [ ] T008 [US1] `MainPage.xaml`/`.cs` — `BlazorWebView HostPage="wwwroot/index.html"` + `RootComponent Selector="#app" ComponentType=Routes`; fallback: build page bằng C# nếu XAML pipeline không chạy (research R6)

### Task 9: T009 Host page link

- [ ] T009 [US1] `wwwroot/index.html` — **link trước**: `<Content Include="..\CreatorFlow.App\wwwroot\index.html" Link="wwwroot\index.html" />` trong csproj; fail manifest → fallback copy (research R5)

### Task 10: T010 Spike runtime trên WSL

- [ ] T010 [US1] Spike runtime B0–B5 theo [quickstart.md](./quickstart.md): check WSL sống → setup Kali (GTK4/WebKitGTK6 + dotnet-install.sh) → `dotnet run` → env fallback `GDK_BACKEND=x11 GSK_RENDERER=cairo` nếu cần

### Task 11: T011 Fix iterations / fallback threshold

- [ ] T011 [US1] Nếu app không render nhưng template baseline render được → tối đa 2 iteration fix (issue tracker `dotnet/maui-labs` + preview mới nhất) theo research R9; vẫn fail do backend → **dừng, hỏi user**

### Task 12: T012 Evidence package

- [ ] T012 [US1] **Evidence bắt buộc** (FR-007): screenshot cửa sổ thật → `specs/001-linux-gtk4-target/evidence/linux-home.png` + `run-notes.md`; kèm `build-windows.log` + `test-results.txt`

**Checkpoint**: US1 hoàn thành — app chạy trên Linux với screenshot evidence

---

## Phase 4: User Story 2 - Không phá vỡ các nền tảng hiện có (Priority: P2)

**Goal**: Windows build/run/test không đổi.

**Independent Test**: Build app Windows + toàn bộ test suite pass.

### Task 13: T013 Full test suite

- [ ] T013 [P] [US2] `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj` → pass toàn bộ (gồm test mới T004)

### Task 14: T014 Regression Windows

- [ ] T014 [US2] Regression Windows: `dotnet build CreatorFlow.App/CreatorFlow.App.csproj -f net10.0-windows10.0.19041.0` → 0 error; F5 chạy app, Home page như trước (smoke SC-003); xác nhận `CreatorFlow.App` không có file nào bị sửa (git diff)

**Checkpoint**: US1 + US2 đều pass độc lập

---

## Phase 5: User Story 3 - Developer verify được trên Linux theo tài liệu (Priority: P3)

**Goal**: AGENTS.md chứa đủ lệnh Linux, fresh run theo tài liệu thành công.

**Independent Test**: Làm theo AGENTS.md từ checkout sạch → app chạy, screenshot lấy được.

### Task 15: T015 Cập nhật AGENTS.md

- [ ] T015 [US3] Cập nhật `AGENTS.md`: mục Linux (setup WSL Kali, build Windows, run trên WSL, env fallback `GDK_BACKEND=x11 GSK_RENDERER=cairo`, gotcha Kali `dotnet-install.sh`, backend experimental + pin version, evidence screenshot); giữ nguyên các mục hiện có

**Checkpoint**: Toàn bộ user stories hoàn thành

---

## Phase 6: Polish & Cross-Cutting Concerns

### Task 16: T016 Validation cuối theo quickstart

- [ ] T016 [P] Chạy toàn bộ [quickstart.md](./quickstart.md) (B1→B7) như validation cuối; hoàn thiện `evidence/`

### Task 17: T017 Anti-song-song

- [ ] T017 Review anti-song-song: design doc `docs/superpowers/specs/2026-11-29-linux-gtk4-host-design.md` đã gộp vào Spec Kit → xóa file + ghi chú trong commit (AGENTS.md workflow)

### Task 18: T018 Commit

- [ ] T018 Commit theo nhóm logic (scaffold+spike / core+head / evidence+docs); message tiếng Việt

---

## Dependencies & Execution Order

### Phase Dependencies

- **Setup (Phase 1)**: no dependencies
- **Foundational (Phase 2)**: depends on Phase 1 — **blocks mọi user story** (spike T003)
- **US1 (Phase 3)**: depends on Phase 2; T004 [P] có thể viết song song với T005–T009
- **US2 (Phase 4)**: depends on Phase 2; T013 sau T004; T014 sau T001 (head đã vào solution)
- **US3 (Phase 5)**: depends trên US1 đã chạy thật (T010–T012) để tài liệu đúng bằng chứng
- **Polish (Phase 6)**: depends tất cả stories

### Parallel Opportunities

- T004 ∥ T005–T009 (khác file: Test vs head)
- T013 ∥ T014 (test vs build — cùng có thể chạy song song)

## Notes

- Commit sau mỗi phase hoặc nhóm logical group.
- Exit policy khi T003 fail: research R8 + plan.md — không tự ý tách solution, báo user nếu cần quyết định.
- Không sửa file trong `CreatorFlow.App/` (App đóng băng — goal 2 spec).
