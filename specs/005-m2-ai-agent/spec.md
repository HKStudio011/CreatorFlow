# Feature Specification: M2 — AI Agent trên canvas

**Feature Branch**: `005-m2-ai-agent`

**Created**: 2026-12-03

**Status**: Draft

**Input**: Design `docs/superpowers/specs/2026-12-01-creatorflow-personal-design.md` §5.4 — phase M2: chat agent trên canvas với LLM local (OpenAI-compatible), tools thao tác canvas/workspace/memory, session lưu file.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Chat với LLM local ngay trong project (Priority: P1)

Trong một project, user mở panel chat, gửi tin nhắn và nhận câu trả lời streaming từ model LLM chạy local (Unsloth/LM Studio/Ollama/llama.cpp — cấu hình `llmBaseUrl` + optional `llmApiKey` trong settings).

**Why this priority**: Chat là giao diện chính của agent — không có nó các tính năng agent khác vô nghĩa.

**Independent Test**: Với server local đang chạy, gửi một câu hỏi → nhận câu trả lời đúng (không lỗi mạng/format), log lại được cuộc hội thoại.

**Acceptance Scenarios**:

1. **Given** `llmBaseUrl` trỏ vào server local đang chạy, **When** user gửi "Xin chào", **Then** app nhận được câu trả lời từ model và hiển thị dần (streaming).
2. **Given** `llmBaseUrl` sai/không có server, **When** gửi tin nhắn, **Then** app báo lỗi rõ (không kết nối được) chứ không treo.
3. **Given** model hỗ trợ tool calling, **When** cuộc hội thoại diễn ra, **Then** toàn bộ messages (user/assistant) được lưu lại vào file session.

---

### User Story 2 - Agent thao tác canvas qua tools (Priority: P1)

User ra lệnh bằng ngôn ngữ tự nhiên ("tạo node text 'cảnh 1: buổi sáng'"), agent gọi đúng tool canvas để tạo node lên canvas hiện tại; thay đổi nhìn thấy ngay trên canvas và được lưu khi user bấm Lưu.

**Why this priority**: Đây là giá trị cốt lõi của "agent trên canvas" — không chỉ chat suông mà thay đổi được tài liệu.

**Independent Test**: Gọi tool canvas trực tiếp (unit test) → node được tạo/sửa đúng trong `CanvasDocument`; với model thật: ra lệnh tạo node → node xuất hiện.

**Acceptance Scenarios**:

1. **Given** canvas đang mở, **When** agent gọi tool `create_text_node` với nội dung "cảnh 1", **Then** một node text mới xuất hiện trên canvas với nội dung đó.
2. **Given** node text đã có, **When** agent gọi tool `update_text_node` với id node và nội dung mới, **Then** nội dung node được cập nhật đúng.
3. **Given** agent muốn đọc canvas, **When** gọi tool `get_canvas_summary`, **Then** tool trả về danh sách node/edge hiện có (id, type, nội dung tóm tắt) để agent ra quyết định tiếp.
4. **Given** user bấm Lưu sau khi agent tạo node, **Then** `canvas.json` chứa node do agent tạo.

---

### User Story 3 - Nhiều phiên chat, lưu và mở lại (Priority: P2)

User tạo nhiều phiên chat trong một project, đổi tên/xóa phiên, và khi mở lại project thấy đầy đủ lịch sử từng phiên.

**Why this priority**: Người dùng thật làm việc theo nhiều luồng ý tưởng; mất lịch sử phiên là mất ngữ cảnh.

**Independent Test**: Tạo 2 phiên, thêm message vào mỗi phiên → đóng/mở project → lịch sử 2 phiên vẫn đúng.

**Acceptance Scenarios**:

1. **Given** phiên mới được tạo, **When** gửi message đầu tiên, **Then** file `agents/<id>.json` được tạo trong project chứa message đó.
2. **Given** 2 phiên có lịch sử khác nhau, **When** mở lại project, **Then** danh sách phiên hiển thị đúng và mở từng phiên thấy lịch sử tương ứng.
3. **Given** một phiên, **When** user đổi tên phiên, **Then** tên mới được lưu; khi xóa phiên, file session bị xóa khỏi project.

---

### User Story 4 - Tools workspace + memory (Priority: P3)

Agent có thể đọc/ghi file trong project (giới hạn trong workspace) và ghi nhớ thông tin dài hạn vào `memory.json` để dùng lại ở các phiên sau.

**Why this priority**: Bổ trợ cho agent nhưng không chặn luồng chính (chat + canvas).

**Independent Test**: Gọi tool workspace/memory trực tiếp (unit test) — file đúng, guard vẫn giữ.

**Acceptance Scenarios**:

1. **Given** file `note.txt` trong project, **When** agent gọi `read_workspace_file`, **Then** tool trả về nội dung file đúng; path `../x` bị từ chối.
2. **Given** agent ghi `user_preference = "phong cách anime"` qua `remember`, **Then** `memory.json` chứa giá trị đó và tool `recall` đọc lại được ở phiên khác.
3. **Given** user tắt web tools (mặc định), **When** agent chạy offline, **Then** mọi acceptance trên vẫn đạt (không cần internet).

---

### Edge Cases

- Model không trả về tool call đúng định dạng → app báo lỗi rõ, không crash; vẫn giữ lịch sử chat.
- Tool bị gọi với tham số sai (thiếu id, nội dung rỗng) → tool trả lỗi có chủ đích, không ghi dữ liệu hỏng.
- `llmApiKey` rỗng (Ollama/LM Studio) → request không kèm Authorization.
- Server local mất kết nối giữa chừng → lỗi được báo trong chat, lịch sử đã có vẫn giữ.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Dùng **`Microsoft.Extensions.AI` (`IChatClient`)** với adapter OpenAI chính thức; cấu hình `llmBaseUrl` + optional `llmApiKey` từ `AppSettings` (đã có ở M0).
- **FR-002**: `AgentRuntime` (Core) quản lý vòng chat: gửi message → streaming response → lưu messages vào `agents/<id>.json`; test được không cần UI.
- **FR-003**: Tools dạng `AIFunction`: `get_canvas_summary`, `create_text_node`, `update_text_node`, `read_workspace_file`, `write_workspace_file`, `remember`, `recall` — mỗi tool validate tham số và trả lỗi rõ khi sai.
- **FR-004**: `get_canvas_summary`/`create_text_node`/`update_text_node` thao tác qua `CanvasStore` trên `CanvasDocument` đang mở; thay đổi phản ánh lên UI canvas.
- **FR-005**: `read_workspace_file`/`write_workspace_file` đi qua `IWorkspaceFiles` (giữ path + reparse guard); `remember`/`recall` dùng `memory.json` trong project.
- **FR-006**: Session = file `agents/<id>.json` (id, title, created, messages[] với role/content/time); tạo/đổi tên/xóa/mở lại đúng.
- **FR-007**: `webFetch`/`webSearch` là **tùy chọn, mặc định TẮT** — mọi acceptance bắt buộc phải chạy được offline.
- **FR-008**: Evidence **không screenshot** — unit test tools/session + log chat thật với model local (artifact) + xác nhận của user.

### Key Entities

- **AgentSession**: `id`, `title`, `createdUtc`, `messages[]`.
- **ChatMessage**: `role` (user|assistant|system|tool), `content`, `timestampUtc`.
- **AppSettings (đã có)**: `llmBaseUrl`, `llmApiKey`.

## Success Criteria *(mandatory)*

- **SC-001**: Unit test tools + session pass; toàn bộ suite cũ + mới pass.
- **SC-002**: Với server local thật của user, gửi chat và nhận response đúng, có **log/artifact cuộc hội thoại** lưu trong project.
- **SC-003**: Agent tạo được node text trên canvas bằng lệnh tự nhiên (user xác nhận + `canvas.json`).
- **SC-004**: Mở lại project thấy đủ lịch sử phiên và node do agent tạo.

## Assumptions

- Model local của user có tool calling (Unsloth/LM Studio hỗ trợ); nếu model cụ thể không hỗ trợ, app vẫn chat được (tools chỉ chạy khi model yêu cầu).
- M2 chưa gồm sub-agent/delegation/automations/MCP — để phase nâng cao.
- Linux best-effort: Core agent runtime đa nền; UI test trên Windows.
