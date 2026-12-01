# Feature Specification: M0 — Workspace (CreatorFlow Personal)

**Feature Branch**: `003-m0-workspace-project`

**Created**: 2026-12-01

**Status**: Draft

**Input**: Design `docs/superpowers/specs/2026-12-01-creatorflow-personal-design.md` (đã approve) — phase M0 của lộ trình rebuild Toonflow bằng .NET, local-first.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Tạo và mở project dạng file (Priority: P1)

Người dùng tạo một project mới trong app: app tạo thư mục project trong workspace, khởi tạo file canvas rỗng và settings mặc định. Khi mở lại app, project đó xuất hiện trong danh sách và mở ra được file tree của nó.

**Why this priority**: Workspace là nền cho toàn bộ lộ trình (canvas, agent, media đều đọc/ghi vào project) — không có nó các phase sau không tồn tại được.

**Independent Test**: Tạo project mới → thư mục + file khởi tạo tồn tại trên đĩa; đóng/mở app → project có trong danh sách; mở project → file tree hiển thị đúng các file vừa tạo.

**Acceptance Scenarios**:

1. **Given** app đang chạy, **When** user tạo project tên `demo1`, **Then** thư mục `workspaces/demo1/` tồn tại kèm `canvas.json` rỗng hợp lệ (đọc JSON được) và project xuất hiện trong danh sách.
2. **Given** project `demo1` đã tồn tại, **When** user mở app lại, **Then** `demo1` nằm trong danh sách project và mở được file tree.
3. **Given** tên project chứa ký tự không hợp lệ cho tên thư mục (`/ \ : * ? " < > |`), **When** tạo project, **Then** app báo lỗi rõ ràng, không tạo thư mục rác.

---

### User Story 2 - Thao tác file an toàn, không mất dữ liệu (Priority: P2)

Mọi ghi file trong project đều an toàn: ghi đè không bao giờ để lại file nửa vỡ, tạo file mới không ghi đè file đã có trừ khi được phép, và không thao tác được ra ngoài thư mục project.

**Why this priority**: Dữ liệu project của user là tài sản — ghi nửa vỡ hoặc ghi nhầm ra ngoài là mất dữ liệu.

**Independent Test**: Gọi file service trực tiếp (unit test) — không cần UI.

**Acceptance Scenarios**:

1. **Given** `note.txt` có nội dung cũ, **When** ghi đè bằng atomic write, **Then** file cuối chứa đúng nội dung mới, không có file tạm sót lại trong thư mục.
2. **Given** `note.txt` đã tồn tại, **When** ghi với chế độ "chỉ tạo mới" (exclusive), **Then** thao tác báo lỗi và nội dung cũ không đổi.
3. **Given** đường dẫn `../outside.txt` hoặc absolute path ra ngoài project, **When** gọi bất kỳ thao tác nào, **Then** bị từ chối (path guard) và không có file nào được tạo ở ngoài project.
4. **Given** tên file trùng khi rename, **When** rename sang tên đã tồn tại, **Then** không ghi đè — báo lỗi.

---

### User Story 3 - Settings lưu cấu hình cho các phase sau (Priority: P3)

Cấu hình app (provider LLM baseUrl/apiKey, ComfyUI url, ngôn ngữ) được lưu vào `settings.json` và đọc lại khi mở app — sẵn sàng cho M2/M3.

**Why this priority**: Cần cho các phase sau nhưng không chặn việc dùng workspace ngay.

**Independent Test**: Lưu settings → file `settings.json` tồn tại đúng nội dung; đọc lại → giá trị khớp.

**Acceptance Scenarios**:

1. **Given** chưa có settings, **When** lưu `llmBaseUrl = http://localhost:1234/v1`, **Then** `settings.json` chứa giá trị đó và lần đọc tiếp theo trả về đúng.
2. **Given** settings đã có, **When** lưu lần nữa, **Then** ghi đè toàn bộ (không merge), file luôn là JSON hợp lệ.

---

### Edge Cases

- Thư mục workspace chưa tồn tại → tự tạo khi khởi động/tạo project.
- Tên project trùng → báo lỗi, không ghi đè project cũ.
- File đang bị app khác khóa → lỗi được báo rõ (không nuốt exception).
- Dữ liệu `settings.json` hỏng (JSON sai) → báo lỗi rõ, không crash app khi mở.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Project = một thư mục trong `data/workspaces/` (dev) hoặc `%AppData%/CreatorFlow/workspaces/` (khi đóng gói); tự tạo thư mục gốc nếu chưa có.
- **FR-002**: `IWorkspaceFiles` (Core) cung cấp: `list`, `readText`, `readJson`, `write`, `writeJson`, `rename`, `remove`, `mkdir` — tất cả theo relative path trong project.
- **FR-003**: Ghi file dùng **atomic write** (file tạm + rename), không để lại file tạm sau khi xong.
- **FR-004**: Chế độ **exclusive create** — từ chối ghi khi file đã tồn tại; rename không được ghi đè đích đã có.
- **FR-005**: **Path guard** — từ chối `..`, absolute path, và mọi đường dẫn resolve ra ngoài thư mục project.
- **FR-006**: UI cho phép tạo project (validate tên), liệt kê project, mở project xem **file tree** cơ bản.
- **FR-007**: `AppSettings` (singleton) lưu/đọc `settings.json` — full overwrite, JSON hợp lệ, báo lỗi rõ khi file hỏng.
- **FR-008**: **Evidence không dùng screenshot** — chấp nhận bằng test suite + log + file artifact + xác nhận của user.

### Key Entities

- **Project**: tên, thư mục, file khởi tạo (`canvas.json` rỗng).
- **Workspace file entry**: `name`, relative `path`, `type` (file|directory).
- **AppSettings**: `llmBaseUrl`, `llmApiKey` (optional), `comfyUiUrl`, `language`.

## Success Criteria *(mandatory)*

- **SC-001**: `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj` pass toàn bộ (cũ + mới).
- **SC-002**: Unit test chứng minh được: atomic write không sót file tạm, exclusive create không ghi đè, path guard chặn `..`/absolute, rename không ghi đè.
- **SC-003**: Tạo project mới và mở lại app: project + file tree đúng (xác nhận bằng file trên đĩa + user kiểm tra).
- **SC-004**: Một developer follow AGENTS.md từ checkout sạch build + chạy test thành công, không bước ngoài tài liệu.

## Assumptions

- Phạm vi M0 **không** gồm canvas UI (node editor), agent, media, timeline — chỉ nền workspace.
- Linux (`App.Linux`) best-effort: Core (file service) chạy được đa nền; UI test trên Windows là đủ cho M0.
- Evidence theo quy ước mới: **không chụp screenshot** (user quyết 2026-12-01).
