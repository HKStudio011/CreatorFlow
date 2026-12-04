# Feature Specification: M3 — ComfyUI Media Generation

**Feature Branch**: `006-m3-comfyui-media`

**Created**: 2026-12-04

**Status**: Draft

**Input**: Design `docs/superpowers/specs/2026-12-01-creatorflow-personal-design.md` §5.5 — phase M3: sinh ảnh/video bằng ComfyUI local với progress thật và lưu vào assets, generation nodes trên canvas.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Sinh ảnh từ prompt với progress thật (Priority: P1)

Trong trang Media, user nhập prompt, chọn workflow, bấm Tạo → app gửi workflow lên ComfyUI local, hiển thị progress theo thởi gian thực (step N/M), rồi hiển thị ảnh kết quả và cho phép lưu vào `assets/` của project.

**Why this priority**: Đây là tính năng sinh nội dung đầu tiên có giá trị thật của app — nền cho mọi video generation sau.

**Independent Test**: Với ComfyUI local đang chạy, gửi một prompt đơn giản → ảnh được sinh ra, progress cập nhật đúng, file output tải về được.

**Acceptance Scenarios**:

1. **Given** ComfyUI local đang chạy với model ảnh đã cài, **When** user bấm Tạo với prompt hợp lệ, **Then** app nhận được `prompt_id` và bắt đầu hiển thị progress theo thởi gian thực từ WebSocket.
2. **Given** generation đang chạy, **When** hoàn thành, **Then** app hiển thị ảnh output và nút "Lưu vào assets" hoạt động; bấm lưu → file ảnh có trong `assets/` của project.
3. **Given** ComfyUI không chạy/không kết nối được, **When** bấm Tạo, **Then** app báo lỗi rõ (không kết nối được) chứ không treo.

---

### User Story 2 - Generation node trên canvas (Priority: P2)

Trên canvas, user tạo một generation node (image/video), nhập prompt + tham số, chạy generation ngay tại node → output trở thành asset node mới liên kết từ generation node.

**Why this priority**: Generation phải nằm trong workflow canvas (kịch bản → node → media) chứ không chỉ trang riêng.

**Independent Test**: Tạo generation node trên canvas, chạy → node output (image/video) xuất hiện và được liên kết từ generation node.

**Acceptance Scenarios**:

1. **Given** một generation node trên canvas, **When** user bấm Run với prompt hợp lệ, **Then** app gửi workflow và hiển thị progress ngay tại node.
2. **Given** generation hoàn thành, **Then** một asset node (image hoặc video) mới xuất hiện trên canvas, có edge từ generation node tới nó, và asset được lưu trong `assets/`.
3. **Given** user bấm Lưu canvas, **Then** generation node (prompt, params, trạng thái) được lưu trong `canvas.json`.

---

### User Story 3 - Task generation được theo dõi và khôi phục (Priority: P3)

Mỗi generation được ghi thành `mediaTasks/<id>.json` (pending/running/done/error + output paths) nên khi đóng/mở lại app, user vẫn thấy trạng thái task và output đã tải được.

**Why this priority**: Generation có thể chạy lâu; mất trạng thái task khi đóng app là trải nghiệm tệ.

**Independent Test**: Tạo task → đóng/mở lại app → task list hiển thị đúng trạng thái + output path.

**Acceptance Scenarios**:

1. **Given** một task đang chạy hoặc đã xong, **When** mở lại app, **Then** danh sách task trong Media page hiển thị đúng trạng thái (running/done/error) và output path nếu có.
2. **Given** task lỗi (server down giữa chừng), **When** mở lại app, **Then** task hiển thị trạng thái error kèm lý do.

---

### Edge Cases

- Prompt rỗng → báo lỗi trước khi gửi, không tạo task.
- ComfyUI trả lỗi validation workflow (`node_errors`) → hiển thị lỗi chi tiết từ server.
- Output lớn (video dài) → preview theo cap 25MB (giống M1); file output vẫn lưu đủ.
- Mất kết nối WebSocket giữa generation → task được đánh dấu error/unknown, không treo UI.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: `IMediaProvider` (Core) với `SubmitAsync`/`GetTaskAsync`/`DownloadAsync` cho text→image, image→image, text→video, image→video; `ComfyUiMediaProvider` implement bằng **bare path** `/prompt`, `/history`, `/view`, `/upload/image`, `/ws?clientId=`.
- **FR-002**: `MediaTask` model + store: `mediaTasks/<id>.json` (id, type, status pending|running|done|error, prompt, params, promptId, outputPaths[], errorMessage, createdUtc, updatedUtc).
- **FR-003**: Progress theo thởi gian thực từ WebSocket (`executing`, `progress` (value/max), `execution_success`, `execution_error`) → cập nhật `MediaTask` và UI.
- **FR-004**: Output tải về qua `/view` và lưu vào `assets/` của project (atomic, exclusive).
- **FR-005**: Generation node trên canvas với prompt/params/run/progress; output tạo asset node có edge từ generation node; node lưu trong `canvas.json`.
- **FR-006**: Workflow templates JSON (text2img, img2img, text2video) trong `assets/workflows/` (do user export từ ComfyUI "Export API"); provider điền tham số vào node inputs theo template.
- **FR-007**: Evidence **không screenshot** — unit test provider với fake HTTP + artifact generation thật (ảnh output + task json + log).

### Key Entities

- **MediaTask**: `id`, `type`, `status`, `prompt`, `params`, `promptId`, `outputPaths[]`, `errorMessage`, `createdUtc`, `updatedUtc`.
- **MediaGenerationNode (canvas)**: node `type=imageGeneration|videoGeneration`, data `{ prompt, workflow, params, taskId }`.
- **MediaAsset**: `assets/<file>` + `MediaTask.outputPaths`.

## Success Criteria *(mandatory)*

- **SC-001**: Unit test provider (submit → promptId, poll → done, download → bytes) pass với fake HTTP; toàn bộ suite cũ + mới pass.
- **SC-002**: Với ComfyUI local thật, sinh được ảnh từ prompt, có artifact output + task json + log progress (không screenshot).
- **SC-003**: Generation node trên canvas tạo asset node có edge, lưu được trong `canvas.json`.
- **SC-004**: Mở lại app thấy task list đúng trạng thái + output path.

## Assumptions

- User tự cài ComfyUI + model (SDXL/Wan); app chỉ kết nối, không quản lý runtime/model.
- Workflow JSON do user export từ ComfyUI "Export API" và đặt vào `assets/workflows/`.
- Evidence theo rule: **không screenshot** (FR-007).
