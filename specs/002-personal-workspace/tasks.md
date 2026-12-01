# Tasks: Personal Workspace (M0)

**Input**: Design documents from `/specs/002-personal-workspace/`
**Prerequisites**: plan.md, spec.md, research.md, data-model.md, contracts/, quickstart.md

**Tests**: bắt buộc (FR-007). Runtime evidence: app Windows tạo/mở project + file tree (screenshot).

## Phase 1: Core — file service

### Task 1: T001 Interface + models

- [ ] T001 `CreatorFlow.Core/Workspace/IWorkspaceFiles.cs` + `WorkspaceEntry` (name/path/type/size) theo data-model.

### Task 2: T002 WorkspaceFiles implementation

- [ ] T002 `WorkspaceFiles.cs`: path guard (R2), atomic write (R1), exclusive CreateNew, List/Read(+Text/Json)/Write(+Text/Json)/Rename/Remove/Mkdir.

### Task 3: T003 Tests WorkspaceFiles

- [ ] T003 `WorkspaceFilesTests.cs`: atomic (không sót tmp), exclusive (nội dung cũ nguyên vẹn), guard (`..`, rooted, ngoài root), Unicode, CRUD, Rename target tồn tại → lỗi, Remove recursive, Mkdir parent phải tồn tại.

## Phase 2: Project & settings service

### Task 4: T004 WorkspacePaths + WorkspaceService

- [ ] T004 `WorkspacePaths.ResolveRoot()` (dev/packaged/env override) + `WorkspaceService`: ListProjects/CreateProject(validate + duplicate)/OpenProject.

### Task 5: T005 Tests WorkspaceService

- [ ] T005 `WorkspaceServiceTests.cs`: tạo/mở/list, tên rỗng/ký tự cấm/kết thúc chấm-space, trùng → lỗi không ghi đè, Unicode hợp lệ, mở project không tồn tại → lỗi.

### Task 6: T006 AppSettings + SettingsService + tests

- [ ] T006 `AppSettings` (+ProviderConfig), `SettingsService` (Load/Save full-overwrite, corrupt → default + rename `.corrupt-*`); `SettingsServiceTests.cs`: default khi chưa có, roundtrip, corrupt fallback, providers roundtrip.

## Phase 3: DI + UI

### Task 7: T007 DI ở cả 2 host

- [ ] T007 Đăng ký `WorkspaceService` + `SettingsService` (singleton) trong `CreatorFlow.App/MauiProgram.cs` và `CreatorFlow.App.Linux/MauiProgram.cs`; Load settings lúc startup.

### Task 8: T008 WorkspaceHome.razor

- [ ] T008 Route `/workspace`: danh sách project, form tạo (validate hiển thị lỗi), mở project → điều hướng `/workspace/{name}`.

### Task 9: T009 ProjectFiles.razor

- [ ] T009 Route `/workspace/{name}`: cây file 1 cấp (mở rộng thư mục), xem file text, tạo file/thư mục, đổi tên, xóa (confirm); mọi thao tác qua service (C6).

## Phase 4: Verify + docs

### Task 10: T010 Build + full suite

- [ ] T010 `npm run build` → `dotnet build` App Windows 0/0 → `dotnet test` toàn bộ pass (cũ + mới).

### Task 11: T011 Evidence app Windows

- [ ] T011 Chạy app: tạo project `demo`, tạo/xem/đổi tên/xóa file, trùng tên báo lỗi, đóng-mở lại thấy dữ liệu cũ; screenshot → `specs/002-personal-workspace/evidence/`; trang `/` vẫn đúng (regression).

### Task 12: T012 Docs + commit

- [ ] T012 AGENTS.md: mục Workspace (IWorkspaceFiles contract, root dev/packaged, path guard/atomic); commit theo nhóm (core / ui+di / evidence+docs).
