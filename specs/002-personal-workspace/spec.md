# Feature Specification: Personal Workspace (M0)

**Feature Branch**: `002-personal-workspace`

**Created**: 2026-12-01

**Status**: Draft

**Input**: Design doc `docs/superpowers/specs/2026-12-01-creatorflow-personal-design.md` (đã approve 2026-12-01). M0 trong lộ trình CreatorFlow Personal — nền workspace dạng file cho toàn bộ các phase sau (canvas, agent, media, timeline).

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Tạo và mở project dạng thư mục (Priority: P1)

NgườI dùng tạo project mới (đặt tên), app tạo thư mục project trong vùng workspaces, và có thể mở lại project đó ở lần chạy sau. Mọi dữ liệu của project nằm trong thư mục của nó — dễ backup/copy.

**Why this priority**: Nền của mọi thứ — không có project thì canvas/agent/media không có chỗ lưu.

**Independent Test**: Tạo project "demo" → thư mục tồn tại → đóng app → mở lại → chọn lại project "demo" → app vào được project với dữ liệu cũ.

**Acceptance Scenarios**:

1. **Given** chưa có project, **When** tạo project tên "demo", **Then** thư mục `workspaces/demo` được tạo và app vào project đó.
2. **Given** project đã có file, **When** đóng app và mở lại, **Then** chọn lại project thấy lại file cũ.
3. **Given** tên project trùng, **When** tạo lại cùng tên, **Then** app báo trùng, không ghi đè dữ liệu cũ.
4. **Given** tên có ký tự không hợp lệ cho thư mục, **When** tạo project, **Then** app báo lỗi rõ ràng, không tạo thư mục rác.

---

### User Story 2 - Đọc/ghi file trong workspace an toàn (Priority: P1)

App (và các module sau này) đọc/ghi file trong workspace qua một dịch vụ thống nhất: ghi atomic (không nửa file khi crash), không ghi đè khi tạo file mới trùng tên, không thoát ra ngoài thư mục project.

**Why this priority**: Chống mất dữ liệu — tài sản quan trọng nhất của user. Mọi module sau đều đi qua dịch vụ này.

**Independent Test**: Gọi dịch vụ file: ghi file lớn, đọc lại, đổi tên, xóa; kiểm tra atomic write và path guard.

**Acceptance Scenarios**:

1. **Given** workspace trống, **When** ghi file `note.txt`, **Then** đọc lại đúng nội dung.
2. **Given** ghi file rồi crash giữa chừng (mô phỏng), **Then** file đích không bị nửa nội dung (atomic).
3. **Given** file `note.txt` đã có, **When** tạo file mới cùng tên với chế độ exclusive, **Then** báo trùng, nội dung cũ nguyên vẹn.
4. **Given** đường dẫn chứa `../` hoặc đường dẫn tuyệt đối ngoài workspace, **When** gọi đọc/ghi, **Then** bị từ chối.
5. **Given** file JSON (canvas/settings), **When** ghi, **Then** ghi atomic, đọc parse được.

---

### User Story 3 - Cài đặt app lưu bền (Priority: P2)

Cài đặt app (providers, model, ngôn ngữ…) lưu vào `settings.json`, đọc lại khi mở app. Ghi đè toàn bộ, không merge.

**Why this priority**: Các phase sau cần chỗ lưu cấu hình provider/model — phải có từ M0.

**Independent Test**: Sửa settings → ghi → đọc lại instance mới → giá trị khớp.

**Acceptance Scenarios**:

1. **Given** chưa có settings, **When** đọc, **Then** trả mặc định (không lỗi).
2. **Given** settings đã sửa, **When** ghi rồi đọc lại, **Then** giá trị mới được giữ.
3. **Given** file settings hỏng (JSON lỗi), **When** đọc, **Then** app báo lỗi rõ và fallback mặc định, không crash.

---

### User Story 4 - File tree trong app (Priority: P2)

Trong project, user thấy cây thư mục/file của project (1 cấp mở rộng được), mở file text để xem, tạo file/thư mục mới, đổi tên, xóa.

**Why this priority**: Phần UI tối thiểu để thao tác workspace bằng tay (canvas sau này dùng lại).

**Independent Test**: Mở project → thấy cây file → tạo file `note.txt` → thấy trong cây → mở xem nội dung.

**Acceptance Scenarios**:

1. **Given** project có file/thư mục, **When** mở file tree, **Then** hiển thị đúng cấu trúc.
2. **Given** file text, **When** chọn file, **Then** xem được nội dung.
3. **Given** thao tác tạo/đổi tên/xóa, **When** thực hiện, **Then** cây cập nhật đúng.

---

### Edge Cases

- Tên project có dấu tiếng Việt/khoảng trắng → chấp nhận nếu hệ thống file cho phép; ký tự cấm của Windows (`<>:"/\|?*`) → báo lỗi.
- Workspace bị xóa ngoài app → app phát hiện và quay về màn hình chọn project, không crash.
- File bị khóa bởi process khác → báo lỗi rõ, không ghi đè mù.
- Đường dẫn Unicode dài → hoạt động bình thường trong giới hạn Windows.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Project = thư mục con trong vùng workspaces: dev `data/workspaces/`, đóng gói `%AppData%/CreatorFlow/workspaces/`.
- **FR-002**: Một dịch vụ file duy nhất trong Core (`IWorkspaceFiles`): list/read(+text/json)/write(+json)/rename/remove/mkdir.
- **FR-003**: Ghi file **atomic** (tmp + rename); exclusive create không ghi đè; path guard chống `../`, absolute path, và symlink ra ngoài workspace.
- **FR-004**: `settings.json` full-overwrite, một instance, đọc an toàn khi file hỏng.
- **FR-005**: UI tạo/chọn project + file tree (list, xem text, tạo/đổi tên/xóa).
- **FR-006**: Core không reference MAUI/ASP.NET (đúng quy tắc AGENTS.md); mọi thao tác file của các phase sau phải đi qua dịch vụ này.
- **FR-007**: Test Core cho file service + settings (atomic, exclusive, path guard, Unicode).

## Success Criteria *(mandatory)*

- **SC-001**: Tạo project → mở lại app → vào lại project với dữ liệu cũ, trên Windows thật (evidence).
- **SC-002**: 100% test Core mới + cũ pass.
- **SC-003**: Không thể ghi ra ngoài workspace bằng mọi input (test path guard).
- **SC-004**: File tree thao tác được bằng UI trên Windows (tạo/xem/đổi tên/xóa).

## Assumptions

- `data/` dev bị gitignore (không commit dữ liệu user).
- Tên project map 1:1 tên thư mục; validate ký tự cấm Windows.
- File nhị phân (ảnh/video) đọc/ghi được qua cùng dịch vụ (cho phase media sau), nhưng M0 chỉ demo text/JSON.
