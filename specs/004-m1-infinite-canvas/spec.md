# Feature Specification: M1 — Infinite Canvas cơ bản

**Feature Branch**: `004-m1-infinite-canvas`

**Created**: 2026-12-02

**Status**: Draft

**Input**: Design `docs/superpowers/specs/2026-12-01-creatorflow-personal-design.md` §5.3 — phase M1: node editor trên canvas với 4 loại node cơ bản, lưu/mở `canvas.json` trong project (M0).

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Tạo và sắp xếp node trên canvas (Priority: P1)

Trong một project đã mở, user thêm các node (text, image, video, audio) lên canvas, kéo node đến vị trí mong muốn, zoom/pan vùng nhìn, và nối các node bằng dây (edge) để thể hiện quan hệ.

**Why this priority**: Canvas là nơi làm việc chính của toàn bộ app — mọi tính năng sau (agent, generation, timeline) đều thao tác trên node/edge.

**Independent Test**: Mở project → thêm node từng loại → kéo vị trí, nối dây → lưu → mở lại project thấy đúng node/edge/vị trí.

**Acceptance Scenarios**:

1. **Given** project đã mở, **When** user thêm node text với nội dung "cảnh 1", **Then** node hiện trên canvas với nội dung đó và được ghi vào `canvas.json` khi lưu.
2. **Given** hai node bất kỳ, **When** user nối từ node A sang node B, **Then** một edge xuất hiện và được lưu cùng quan hệ đúng (source=A, target=B).
3. **Given** node đã có, **When** user kéo node sang vị trí mới, **Then** tọa độ node được cập nhật khi lưu.
4. **Given** canvas có nhiều node, **When** user zoom in/out hoặc pan, **Then** vùng nhìn thay đổi nhưng dữ liệu node/edge không đổi.

---

### User Story 2 - Node media gắn với asset trong project (Priority: P2)

User tạo node image/video/audio từ file asset có sẵn trong thư mục `assets/` của project; node hiển thị preview (ảnh hiển thị, video/audio phát được).

**Why this priority**: Node media là vật liệu chính cho generation/timeline sau này — phải gắn được với file thật trong workspace.

**Independent Test**: Đặt 1 ảnh + 1 video + 1 audio vào `assets/` → tạo node từ từng file → preview đúng; file không tồn tại → node báo lỗi rõ.

**Acceptance Scenarios**:

1. **Given** `assets/photo.png` tồn tại, **When** tạo node image từ asset đó, **Then** node hiển thị ảnh preview và lưu đường dẫn tương đối `assets/photo.png`.
2. **Given** `assets/clip.mp4` và `assets/voice.mp3`, **When** tạo node video/audio, **Then** node phát được nội dung tương ứng (có controls).
3. **Given** asset không tồn tại, **When** tạo node từ đường dẫn đó, **Then** app báo lỗi rõ và không tạo node hỏng.

---

### User Story 3 - Lưu và mở lại canvas (Priority: P1)

Mọi thay đổi trên canvas (thêm node, vị trí, nội dung text, edge) được lưu vào `canvas.json` trong project và phục hồi nguyên trạng khi mở lại project.

**Why this priority**: Mất dữ liệu canvas = mất công việc của user; đây là điều kiện tiên quyết để làm tiếp các phase sau.

**Independent Test**: Tạo node/edge → lưu → đóng → mở lại → đúng hình dạng/nội dung/vị trí/quan hệ.

**Acceptance Scenarios**:

1. **Given** canvas đã chỉnh sửa, **When** user bấm Lưu, **Then** `canvas.json` chứa đầy đủ nodes (id, type, position, data) và edges (id, source, target) dưới dạng JSON hợp lệ (camelCase).
2. **Given** `canvas.json` đã lưu, **When** mở lại project, **Then** canvas render lại đúng node/edge/vị trí/nội dung như trước khi đóng.
3. **Given** `canvas.json` bị hỏng, **When** mở project, **Then** app báo lỗi rõ và đề nghị tạo canvas mới thay vì crash.

---

### Edge Cases

- Project chưa có `assets/` → tự tạo khi thêm asset đầu tiên.
- File asset tên trùng khi thêm vào `assets/` → không ghi đè (exclusive create), báo lỗi hoặc đổi tên.
- Node bị xóa → các edge liên quan cũng bị xóa (không còn edge mồ côi).
- `canvas.json` rỗng (M0 tạo) → mở được như canvas trống.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: `CanvasDocument` (Core) gồm `nodes[]` và `edges[]`; node = `{ id, type, x, y, data }`; edge = `{ id, source, target }`; node types M1: `text`, `image`, `video`, `audio`.
- **FR-002**: Node `text` chứa nội dung văn bản; node `image`/`video`/`audio` chứa `assetPath` tương đối trong project và preview được.
- **FR-003**: Canvas UI cho phép thêm node, kéo vị trí, zoom/pan, tạo/xóa edge, xóa node (kèm edge liên quan).
- **FR-004**: Asset được thêm vào `assets/` của project bằng thao tác chọn file từ máy (copy vào, **không ghi đè** khi trùng tên).
- **FR-005**: Lưu/mở canvas qua `IWorkspaceFiles` với JSON camelCase; file hỏng → báo lỗi rõ và đề nghị tạo mới.
- **FR-006**: Dùng **Z.Blazor.Diagrams** cho node editor (spike hiệu năng trong WebView); không kéo framework JS lớn.
- **FR-007**: Evidence **không screenshot** — test Core + build + file `canvas.json` artifact + xác nhận của user.

### Key Entities

- **CanvasDocument**: `nodes`, `edges`.
- **CanvasNode**: `id`, `type`, `x`, `y`, `data` (text content hoặc assetPath).
- **CanvasEdge**: `id`, `source`, `target`.
- **Asset reference**: đường dẫn tương đối `assets/<file>`.

## Success Criteria *(mandatory)*

- **SC-001**: Test Core (model + persistence + xóa node kèm edge) pass; toàn bộ suite cũ + mới pass.
- **SC-002**: App build 0 error; thêm/sửa/nối/xóa node trên canvas hoạt động (user xác nhận).
- **SC-003**: Lưu → mở lại project: node/edge/vị trí/nội dung giữ nguyên (kiểm bằng file `canvas.json` + user).
- **SC-004**: Node image/video/audio preview được từ asset thật trong project.

## Assumptions

- Chưa gồm: generation nodes, agent, auto-layout nâng cao, minimap (nếu lib hỗ trợ sẵn thì bật, không bắt buộc), timeline.
- Asset do user tự copy vào project (không tải từ mạng).
- Linux best-effort: Core đa nền; UI test trên Windows.
