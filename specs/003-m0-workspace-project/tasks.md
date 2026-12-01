# Tasks: M0 — Workspace

**Input**: Design documents from `/specs/003-m0-workspace-project/`
**Prerequisites**: [plan.md](./plan.md), [spec.md](./spec.md)

**Tests**: Bắt buộc cho US2/US3 (unit test Core) + smoke build. **Evidence KHÔNG screenshot** — test + artifact + user xác nhận.

## Format: `[ID] [P?] [Story] Description`

---

## Phase 1: Core — file service

### Task 1: T001 WorkspacePaths + WorkspaceEntry + IWorkspaceFiles

- [ ] T001 Tạo `CreatorFlow.Core/Workspace/WorkspacePaths.cs` (root workspace dev vs AppData, resolve + **path guard**: chặn `..`, absolute, resolve ra ngoài root), `WorkspaceEntry.cs` (`name`, `path`, `type`), `IWorkspaceFiles.cs` (contract list/readText/readJson/write/writeJson/rename/remove/mkdir) — public API có XML doc.

### Task 2: T002 WorkspaceFiles implementation

- [ ] T002 `CreatorFlow.Core/Workspace/WorkspaceFiles.cs`: atomic write (tmp + rename, dọn file tạm), exclusive create, rename không ghi đè, list một cấp thư mục, mkdir (không đệ quy), remove (recursive chỉ khi flag).

### Task 3: T003 [P] Test file service (RED trước)

- [ ] T003 [US2] `CreatorFlow.Test/WorkspaceFilesTests.cs`: atomic write không sót file tạm + nội dung đúng; exclusive create báo lỗi và giữ nguyên nội dung cũ; path guard chặn `..`/absolute (không tạo file ngoài); rename sang tên đã tồn tại → lỗi; mkdir/remove/list cơ bản. Viết test TRƯỚC implementation, xem FAIL rồi mới code.

**Checkpoint**: US2 pass bằng unit test.

---

## Phase 2: Project + settings

### Task 4: T004 ProjectStore

- [ ] T004 `CreatorFlow.Core/Workspace/ProjectStore.cs`: tạo project (validate tên — ký tự cấm `/ \ : * ? " < > |`, trùng tên báo lỗi), khởi tạo `canvas.json` rỗng hợp lệ, liệt kê project, mở project trả `IWorkspaceFiles` theo project; `ProjectInfo.cs`.

### Task 5: T005 [P] Test ProjectStore

- [ ] T005 [US1] `CreatorFlow.Test/ProjectStoreTests.cs`: tạo project → thư mục + `canvas.json` đọc JSON được; liệt kê có project; tên không hợp lệ → lỗi; trùng tên → lỗi.

### Task 6: T006 AppSettings

- [ ] T006 `CreatorFlow.Core/Workspace/AppSettings.cs`: model (`llmBaseUrl`, `llmApiKey?`, `comfyUiUrl`, `language`) + load/save `settings.json` (full overwrite, JSON hợp lệ, file hỏng → lỗi rõ). Singleton qua DI ở App.

### Task 7: T007 [P] Test AppSettings

- [ ] T007 [US3] `CreatorFlow.Test/AppSettingsTests.cs`: save → file chứa giá trị; load lại khớp; ghi đè full (không merge); JSON hỏng → exception rõ.

**Checkpoint**: US1 + US3 pass bằng unit test.

---

## Phase 3: UI + evidence

### Task 8: T008 Trang Projects.razor

- [ ] T008 [US1] `CreatorFlow.UI/Components/Projects.razor` (route `/projects`): input tên + nút tạo (hiển thị lỗi validate), danh sách project từ `ProjectStore`, chọn project → file tree (gọi `IWorkspaceFiles.list`). Đăng ký service vào `MauiProgram` của App (và App.Linux nếu cần). Chạy `npm run build` trước `dotnet build`.

### Task 9: T009 Verify + evidence

- [ ] T009 `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj` pass toàn bộ (cũ 7 + mới); build App Windows 0 error; ghi `specs/003-m0-workspace-project/evidence/test-results.txt` + `run-notes.md` (không screenshot). User xác nhận tạo/mở project trên app thật.

### Task 10: T010 Commit

- [ ] T010 Commit theo nhóm (core+test / ui+evidence), message tiếng Việt.

---

## Dependencies & Execution Order

- T001 → T002 → T003 (TDD: T003 viết trước, T002 implement sau khi test fail).
- T004/T006 có thể song song sau T002; T005/T007 sau T004/T006.
- T008 sau T004; T009 sau tất cả; T010 cuối.

## Notes

- Không đụng `CreatorFlow.App` ngoài đăng ký DI service trong `MauiProgram.cs` (được phép — không phải đóng băng như feature Linux).
- Evidence: test + file artifact + user xác nhận (không chụp hình).
