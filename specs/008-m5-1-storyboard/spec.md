# Feature Specification: M5.1 — Storyboard qua `delegate_task`

**Feature Branch**: `008-m5-storyboard-delegation`

**Created**: 2026-12-05

**Status**: Approved 2026-12-05

**Input**: Roadmap M5 + user chọn **B — `delegate_task` trong agent loop**.

## Intent & Why

Parent agent có thể giao việc cho một child agent có session và audit trail riêng. Ứng dụng đầu tiên là từ yêu cầu của user tạo storyboard có cấu trúc, xem trước rồi mới áp dụng vào canvas. Điều này mở khả năng delegation cho các task sau nhưng vẫn giữ kiểm soát budget, quyền ghi và trải nghiệm người dùng.

## Goals

- `delegate_task` trong function-invoking loop của parent agent.
- Child session độc lập, chỉ dùng tools đọc, không nested delegation.
- Storyboard JSON có schema rõ, preview trước khi Apply.
- Apply tạo `Shot` nodes + ordered edges, thay nhóm Shot cũ nhưng giữ các node khác.
- Delegation/storyboard preview và audit được khôi phục khi mở lại project.

## Non-goals / Anti-goals

- Không nested delegation, parallel child hoặc multi-agent swarm.
- Không cho child quyền ghi workspace/canvas/memory; mọi thay đổi canvas đều qua Apply của user.
- Không tự động Apply khi JSON vừa được sinh.
- Không Skills, Automation, MCP hoặc A2A trong feature này; chúng thuộc M5.2/M5.3.
- Không để child sessions làm rối danh sách hội thoại chính của user.

## Approaches đã cân nhắc

### A — Storyboard service + child chuyên biệt

Đơn giản và an toàn nhưng chỉ phục vụ storyboard, không tạo cơ chế delegation tổng quát trong agent loop. Không chọn vì user muốn `delegate_task`.

### B — `delegate_task` trong agent loop (đã chọn)

Parent quyết định khi nào cần giao task. `AgentDelegationService` tạo child session, giới hạn budget và trả structured report. Cần kiểm soát nested call và session/UI phức tạp hơn A, nhưng đúng mục tiêu M5 và tái sử dụng được cho task khác.

## Design Decisions

- `delegate_task` nhận `task`, `purpose` (`storyboard` hoặc `general`) và optional `repairOf` (delegation id cần sửa). Parent được hướng dẫn bằng system instruction phải dùng tool này khi user yêu cầu storyboard, không tự bịa JSON thay cho child.
- Tối đa **2 delegation cho mỗi parent user message**, **1 child đang chạy cho mỗi parent**, timeout **120 giây/delegation**, output tối đa **20,000 ký tự**. Vượt budget trả lỗi rõ cho parent, không tạo child mới.
- Child dùng `IChatClient` chung nhưng session mới, chạy tuần tự trong lời gọi tool của parent. Child chỉ có `get_canvas_summary`, `read_workspace_file`, `recall`; không có `delegate_task`, write tools hoặc `remember`.
- Mỗi delegation có record trong `delegations/<id>.json` gồm parent/message/child ids, purpose, task, status `pending/running/done/error/timeout`, raw report/error và timestamps. Child session nằm trong `agents/` nhưng không xuất hiện trong dropdown hội thoại thường.
- Storyboard có `title` và **1–12 shots**. Mỗi shot bắt buộc `title`, `description`, `prompt`, `durationSeconds` trong **0.1–60 giây**. JSON markdown fence được chấp nhận sau khi strip; dữ liệu ngoài schema bị bỏ qua.
- `AgentDelegationService` parse/validate storyboard **ngay trước khi trả tool result** để parent nhận `delegationId`, raw report và `validationErrors`. Parent có thể dùng delegation thứ hai với `repairOf` để sửa; service không tự retry ngoài agent loop. Nếu vẫn invalid, preview báo lỗi và **không tạo/cập nhật node nào**.
- Storyboard được lưu riêng trong `storyboards/<id>.json` với status `pending/invalid/applied/cancelled/stale`, parsed shots, validationErrors và optional `supersededById`. `applied/cancelled` là quyết định của user với draft, không phải execution status của delegation.
- Mỗi parent session chỉ có **một storyboard pending mới nhất**. Draft mới (bao gồm repair) làm draft pending trước thành `stale`; chỉ draft pending mới nhất được Apply. Audit các bản cũ vẫn giữ nhưng không thể Apply.
- Storyboard preview gắn với draft pending nên vẫn hiển thị sau khi mở lại project. Apply/Cancel do user quyết định; Cancel đánh dấu bản nháp đã hủy, không xóa audit record.
- Apply thay toàn bộ `Shot` nodes cũ và edges liên quan, giữ text/image/video/audio/generation nodes khác và edges giữa chúng. Shots mới đặt trái → phải, nối chain theo `shotOrder`.
- `Shot` dùng `ShotTitle`, `TextContent` cho description, `Prompt` cho media prompt, `DurationSeconds`, `ShotOrder`. CanvasSignature phải nhận biết các field mới.
- Evidence **không screenshot**: tests, delegation/session JSON, preview/apply log, canvas.json và acceptance với model thật khi môi trường local sẵn sàng.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Agent tự delegate tạo storyboard và user Apply (Priority: P1)

User yêu cầu storyboard trong AgentChat. Parent gọi `delegate_task(purpose=storyboard)`, child trả draft, user xem shots rồi bấm Apply để tạo nodes/edges.

**Why this priority**: Đây là workflow nâng cao đầu tiên có giá trị trực tiếp: kịch bản → storyboard trên canvas.

**Independent Test**: Với fake client chứng minh tool loop, và với local model thật khi khả dụng, yêu cầu 3 shots → parent tự gọi delegate → draft hợp lệ → Apply → 3 `Shot` nodes nối đúng thứ tự.

**Acceptance Scenarios**:

1. **Given** parent nhận yêu cầu storyboard, **When** model quyết định delegation, **Then** tool được gọi với purpose `storyboard` và child session mới được tạo.
2. **Given** draft hợp lệ, **When** chưa bấm Apply, **Then** canvas không thay đổi; preview vẫn hiển thị sau khi mở lại project.
3. **Given** user bấm Apply, **Then** các `Shot` nodes và chain edges được lưu vào `canvas.json`.
4. **Given** canvas có Shot cũ và asset/text nodes khác, **When** Apply draft mới, **Then** chỉ nhóm Shot cũ bị thay; các node khác giữ nguyên.
5. **Given** JSON sai hoặc thiếu trường, **When** không sửa được sau tối đa 2 delegation, **Then** preview báo lỗi và canvas không đổi.
6. **Given** một storyboard pending, **When** draft mới được tạo hoặc repaired, **Then** draft cũ chuyển `stale`; chỉ draft pending mới nhất có thể Apply.

---

### User Story 2 - Budget và quyền hạn delegation được kiểm soát (Priority: P1)

Parent có thể delegate nhưng không thể tạo vô hạn child hoặc để child tự mutate dữ liệu.

**Why this priority**: `delegate_task` mở một trust boundary mới; mất kiểm soát budget/quyền sẽ gây loop và thay đổi ngoài ý muốn.

**Independent Test**: Gọi delegation lần ba trong cùng parent message → bị từ chối; child cố gọi write/delegate → tool không tồn tại.

**Acceptance Scenarios**:

1. **Given** đã dùng 2 delegation cho một parent user message, **When** parent gọi lần ba, **Then** service trả lỗi budget và không tạo session/record mới.
2. **Given** một child đang chạy, **When** delegation khác được yêu cầu cho cùng parent, **Then** request phải chờ hoặc bị từ chối rõ, không chạy song song.
3. **Given** child session, **When** model liệt kê tools, **Then** chỉ có read-only tools; không `delegate_task`, write hoặc remember.
4. **Given** child vượt timeout 120s, **When** kết thúc, **Then** delegation có status error/timeout và parent nhận report để xử lý.

---

### User Story 3 - Audit và khôi phục delegation (Priority: P2)

User mở lại project và xem trong AgentChat của parent session các delegation gần đây, child report/error và storyboard chưa Apply. Không cần một màn hình audit toàn project.

**Why this priority**: Delegation cần kiểm chứng được và không mất trạng thái giữa các phiên app.

**Independent Test**: Tạo delegation thành công → mở lại store → đúng parent/child/status/report; preview chưa Apply vẫn tồn tại.

**Acceptance Scenarios**:

1. **Given** delegation thành công, **When** đọc `delegations/<id>.json`, **Then** đủ parent/message/child ids, purpose, task, report và timestamps.
2. **Given** child sessions trong `agents/`, **When** mở AgentChat, **Then** dropdown chỉ hiển thị hội thoại chính.
3. **Given** storyboard chưa Apply hoặc đã Cancel, **When** mở lại project, **Then** preview hiển thị đúng trạng thái và không thể Apply hai lần.
4. **Given** delegation `general` hoặc `error/timeout`, **When** mở Delegation activity trong parent AgentChat, **Then** user đọc được raw report hoặc error tương ứng.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: `delegate_task(task, purpose)` tích hợp vào parent tools; parent system instruction hướng dẫn dùng tool cho storyboard.
- **FR-002**: `AgentDelegationService` tạo child session/runtime riêng, tổng hợp report và enforce 2 delegation/message, 1 active/parent, timeout 120s, output 20k.
- **FR-003**: Child chỉ có read-only tools; không nested delegation hoặc mutation.
- **FR-004**: `DelegationRecord` + store trong `delegations/`, execution status pending/running/done/error/timeout, parent/message/child ids và audit timestamps.
- **FR-005**: `AgentDelegationService` parse/validate storyboard trước tool result; JSON thuần hoặc fenced JSON, 1–12 shots, duration 0.1–60s; `validationErrors` trả về parent ngay trong cùng tool loop; optional `repairOf`.
- **FR-006**: `StoryboardDraft` + store trong `storyboards/`, status pending/invalid/applied/cancelled/stale và `supersededById`; chỉ một pending mới nhất/parent session; preview/Apply/Cancel persist; Apply tạo `Shot` nodes + edges và thay nhóm Shot cũ, giữ node khác.
- **FR-007**: AgentChat hiển thị Delegation activity theo parent session với report/error cho `storyboard/general`, cùng preview pending mới nhất; normal session list ẩn child sessions.
- **FR-008**: CanvasSignature bao phủ `ShotTitle`, `DurationSeconds`, `ShotOrder`; reload khôi phục preview và nodes.
- **FR-009**: Evidence unit/integration tests + fake tool loop + real model acceptance khi local LLM sẵn sàng, không screenshot.

### Key Entities

- **DelegationRecord**: ids, `parentSessionId`, `parentMessageUtc`, `childSessionId`, `purpose`, `repairOf`, `task`, execution `status`, raw `report`, `validationErrors[]`, `errorMessage`, created/started/completed timestamps.
- **StoryboardDraft**: `id`, `delegationId`, `title`, `shots[]`, `validationErrors[]`, `status`, `supersededById`, created/applied/cancelled/stale timestamps.
- **StoryboardShot**: `title`, `description`, `prompt`, `durationSeconds`, `shotOrder`.
- **Shot (canvas)**: node type mới với metadata storyboard và chain edges.

## Success Criteria *(mandatory)*

- **SC-001**: Toàn bộ test cũ + mới pass; build Windows/Linux 0 error.
- **SC-002**: Parent tự gọi `delegate_task` trong fake tool loop; budget, timeout, read-only tools và audit được kiểm chứng.
- **SC-003**: Với local model thật, yêu cầu 3 shots tạo draft hợp lệ và Apply được 3 Shot nodes có edges đúng order; nếu model không gọi tool, phải điều chỉnh instruction cho tới khi đạt hoặc ghi blocker rõ.
- **SC-004**: JSON invalid không thay đổi canvas; preview/Apply/Cancel và child-session filtering khôi phục đúng sau reload.
- **SC-005**: OCR Delegate review/security review không còn Important mở; evidence artifacts đầy đủ.

## Builder Check Resolutions

- **Validate/retry**: validate trong `AgentDelegationService` trước tool result; parent chủ động gọi delegation thứ hai với `repairOf`, service không tự retry.
- **Lifecycle**: delegation giữ execution status; storyboard giữ quyết định Apply/Cancel/Stale của user, tránh thay đổi ý nghĩa audit cho `general`.
- **Nhiều draft**: chỉ một pending mới nhất/parent session; draft mới làm draft cũ `stale` và không thể Apply.
- **Audit UI**: Delegation activity trong AgentChat theo parent session, không màn hình toàn project.

## Assumptions & Constraints

- Local LLM OpenAI-compatible hỗ trợ function calling; môi trường hiện tại đã dùng được `FunctionInvokingChatClient`.
- `IChatClient` được dùng tuần tự, không giả định thread-safety cho parallel child.
- Mọi file mới đi qua workspace guards; delegation không được phép bypass workspace containment.
- Docs/plan tiếng Việt; code identifiers tiếng Anh + XML doc comments theo style hiện tại; Core không reference MAUI/ASP.NET.
- Không tạo worktree mới; feature phát triển trên branch `008-m5-storyboard-delegation`.
