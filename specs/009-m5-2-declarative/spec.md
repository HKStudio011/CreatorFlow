# Feature Specification: M5.2 — Declarative Skills & In-app Automation

**Feature Branch**: `009-m5-2-skills-automation`

**Created**: 2026-12-06

**Status**: Approved 2026-12-06

**Input**: Roadmap M5 + user chọn **A — Declarative skills + automation dùng chung skill**.

## Intent & Why

User đóng gói hướng dẫn agent thành các skill local có thể tái sử dụng, chọn skill cho từng parent session, và chạy skill đó theo lịch khi app đang mở. Mọi skill và run đều có file audit, tool allowlist và không cần nạp assembly/code thực thi.

## Goals

- Skill local dễ tạo, kiểm tra và kích hoạt theo parent session.
- `AgentInstructions.Parent` luôn là nền; skill instructions được nối sau theo thứ tự ổn định.
- Automation one-shot/interval chạy đúng lịch khi app mở, có run history và không chạy ngầm khi app đóng.
- Một agent run toàn app tại một thời điểm; không có song song model/canvas mutation.
- Automation tạo session/draft/log nhưng không tự Apply storyboard hoặc export MP4.

## Non-goals / Anti-goals

- Không .NET assembly skills, plugin marketplace, cron expressions hoặc Windows service/scheduled task.
- Không parallel agent run, nested scheduler hoặc auto Apply/export.
- Automation không dùng `delegate_task` hoặc tạo child delegation.
- Không cho skill vượt qua tool allowlist hiện có của app.
- Không chạy bù các lịch đã lỡ khi app mở lại; lần lỡ được ghi `skipped`.
- Không dùng skill instructions làm code thực thi; đây là dữ liệu prompt, không phải assembly.

## Approaches đã cân nhắc

### A — Declarative skills + automation dùng chung skill (đã chọn)

`skill.json + instructions.md`, tool allowlist và task mặc định. Automation gọi cùng `AgentRuntime` với skill instructions/tools, tạo session và run record. Nhỏ, local-first, dễ test và audit.

### B — .NET assembly skills + generic scheduler

Mạnh nhưng trùng M6 plugin, có assembly loading/trust complexity và nhiều hạ tầng không cần thiết cho M5.2. Không chọn.

## Design Decisions

- Mỗi project có tối đa **32 skills**, mỗi skill ở `skills/<id>/skill.json` + `instructions.md` tối đa **64 KiB**. Id chỉ chứa `a-z`, `0-9`, `-`.
- `skill.json` gồm `id`, `name`, `description`, `version`, `tools[]`, `defaultTask`. Tool names chỉ thuộc: `create_text_node`, `update_text_node`, `get_canvas_summary`, `read_workspace_file`, `write_workspace_file`, `remember`, `recall`, `delegate_task`.
- Parent session lưu `EnabledSkillIds`. Skill được sort theo id trước khi nối instructions; `AgentInstructions.Parent` luôn đứng đầu. Không chọn skill nào → behavior M5.1 nguyên trạng.
- Automation lưu `automations/<id>.json`: `name`, `ownerSessionId`, `skillId`, `task`, `scheduleType=once|interval`, `atUtc` hoặc `intervalSeconds`, `enabled`, `nextRunUtc`, `lastRunUtc`, timestamps.
- `once`: `atUtc` bắt buộc ở tương lai khi tạo; sau run → `nextRunUtc=null`, `enabled=false`. `interval`: `intervalSeconds >= 60`, lần chạy đầu theo `nextRunUtc`.
- `AutomationManager` singleton quét **mọi project trong workspace**, mỗi host start một lần. `/automations` có project selector. Background run load `CanvasDocument` riêng từ project, lưu qua store và phát `CanvasChanged(projectName)` để UI project đang mở reload từ disk thay vì giữ diagram cũ.
- Một run agent toàn app tại một thời điểm. Mỗi automation có tối đa một run `queued`; các scheduled trigger lúc đang queued/running được gộp, không tạo run song song. `nextRunUtc` của interval được tính lại khi run bắt đầu thực sự để không tạo backlog.
- `Run now` khi idle dùng cùng scheduled path; khi đang bận báo lỗi ngay và không tạo run mới. Interactive Send dùng chung global semaphore và chờ lock, không tạo run automation mới.
- `delegate_task` chỉ dành cho interactive agent và bị loại khỏi automation tools, có `excludedTools` trong run record. Child/storyboard ownership của M5.1 giữ nguyên; automation không dùng `AgentDelegationService`.
- Nếu app đóng qua giờ: `once` được ghi `skipped` và disable; `interval` ghi một `skipped` rồi chuyển `nextRunUtc` về tương lai. Không chạy bù.
- Persisted `queued/running` khi app đóng được reconcile thành `skipped` với `completedUtc`, không resume và không tạo thêm missed run trùng. `once` disable, `interval` được lên lịch lại tương lai. Graceful shutdown cũng cancel và mark skipped.
- `Run now` dùng cùng đường scheduled run và cùng concurrency guard; không bypass validation/skill allowlist.
- Run record trong `automationRuns/<id>.json`: automation id, owner/session ids, skill id, trigger `scheduled|manual|missed`, status `queued|running|done|error|skipped`, output/error (cap 20,000 ký tự), `excludedTools`, started/completed timestamps.
- Automation session có `ParentSessionId=ownerSessionId` nên không xuất hiện trong normal AgentChat dropdown; run record liên kết để audit.
- Automation chỉ chạy `AgentRuntime` với skill instructions/tools. Không auto Apply storyboard hoặc export MP4.
- `defaultTask` chỉ dùng để prefill/fallback khi form automation task trống, không được gửi vào interactive chat. Effective task sau fallback phải non-empty.
- UI: skill multi-select trong AgentChat + `/automations` có project selector để create once/interval, enable/disable/delete/run now và xem run history.
- Evidence **không screenshot**: tests, skill/automation/run JSON, agent session/draft, acceptance log và real model run khi môi trường sẵn sàng.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Tạo và kích hoạt skill cho parent agent (Priority: P1)

User tạo `skills/storyboard-vi/skill.json` + `instructions.md`, chọn skill đó trong AgentChat. Parent nhận thêm instructions/tools của skill mà không mất `AgentInstructions.Parent`.

**Why this priority**: Skills phải thay đổi được hành vi agent theo cách có cấu hình và kiểm chứng, không phải hard-code prompt mới.

**Independent Test**: Skill A chỉ cho `get_canvas_summary`, skill B cho `create_text_node` → runtime nhận đúng tool subsets và thứ tự instructions.

**Acceptance Scenarios**:

1. **Given** một skill hợp lệ được enable, **When** parent gửi message, **Then** system history gồm `AgentInstructions.Parent` rồi skill instructions theo id order và chỉ tools được allow.
2. **Given** không enable skill, **When** gửi message, **Then** behavior giống M5.1.
3. **Given** duplicate id, unknown tool, instructions >64KiB hoặc >32 skills, **When** load library, **Then** lỗi chỉ rõ file/nguyên nhân và không nạp skill lỗi.
4. **Given** user đổi enabled skills rồi mở lại project, **When** AgentChat load, **Then** `EnabledSkillIds` được khôi phục đúng.

---

### User Story 2 - Automation chạy đúng lịch khi app mở (Priority: P1)

User tạo automation one-shot cho skill, rồi tạo automation interval. App chạy đúng lịch và ghi session/run record.

**Why this priority**: Automation chỉ có giá trị nếu schedule và lifecycle thật, không phải nút Run now đổi tên.

**Independent Test**: `once` trong tương lai gần chạy một lần rồi disable; interval 60s chạy đúng nextRunUtc và tự tính lịch tiếp theo.

**Acceptance Scenarios**:

1. **Given** `once` hợp lệ, **When** tới `atUtc` và app mở, **Then** một run hoàn tất rồi automation disable và không chạy lại.
2. **Given** `interval=60`, **When** tới nextRunUtc, **Then** run được tạo và lịch tiếp theo nằm trong tương lai.
3. **Given** một run đang queued/running, **When** scheduled interval đến tiếp, **Then** trigger được gộp thay vì tạo run song song/backlog; Run now lúc bận báo lỗi và không tạo record mới.
4. **Given** `atUtc` hoặc interval không hợp lệ, **When** tạo automation, **Then** validation báo lỗi trước khi lưu.

---

### User Story 3 - App đóng/mở lại và lịch bị lỡ (Priority: P2)

User đóng app qua giờ scheduled rồi mở lại. App không chạy bù bất ngờ mà ghi run `skipped`.

**Why this priority**: “Chỉ trong app” phải có nghĩa rõ ràng, tránh generation ngoài mong đợi khi vừa mở app.

**Independent Test**: Set `once` quá khứ → startup ghi `skipped`, disable; interval quá khứ → một skipped rồi lịch tương lai.

**Acceptance Scenarios**:

1. **Given** `once` quá khứ, **When** AutomationManager start, **Then** có run `missed/skipped`, automation disable và không gọi model.
2. **Given** interval quá khứ, **When** startup, **Then** chỉ một skipped được ghi và `nextRunUtc` nằm trong tương lai.
3. **Given** app đã đóng, **When** process dừng, **Then** không timer/run nào tiếp tục ngoài process.
4. **Given** run đang queued/running khi app đóng, **When** mở lại app, **Then** run đó chuyển `skipped` có completedUtc, không resume và không tạo thêm missed run trùng; `once` disable còn interval được lên lịch lại.

---

### User Story 4 - Quản lý automation và audit (Priority: P2)

User enable/disable/delete/run now automation và xem run history cùng report/error.

**Why this priority**: User cần kiểm soát lịch và kiểm chứng từng run.

**Independent Test**: Run now tạo `trigger=manual`; disable ngăn scheduled run; delete loại khỏi scheduler nhưng run history vẫn còn.

**Acceptance Scenarios**:

1. **Given** automation enabled, **When** bấm Run now, **Then** một manual run được tạo và output/error lưu được.
2. **Given** automation disabled/deleted, **When** tới lịch cũ, **Then** không scheduled run nào được tạo.
3. **Given** run đã xóa automation khỏi scheduler, **When** mở lại app, **Then** history vẫn đọc được nhưng automation không quay lại.
4. **Given** skill bị xóa/lỗi sau khi automation đã tạo, **When** tới lịch, **Then** run chuyển `error` rõ nguyên nhân, không fallback chạy skill khác.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: `SkillDefinition` + `SkillLibrary` load/validate `skill.json` + `instructions.md`, max 32 skills/64KiB, id format và duplicate handling.
- **FR-002**: `AgentSession.EnabledSkillIds` persist; `SkillInstructionsBuilder` ghép Parent + skills theo id order và tool allowlist.
- **FR-003**: AgentChat cho enable/disable skills và dùng đúng subset tools đã đăng ký sẵn.
- **FR-004**: `AutomationDefinition`/store + validation once/interval/enabled/nextRunUtc.
- **FR-005**: `AutomationManager` singleton start một lần mỗi host và quét mọi project; background canvas load riêng + `CanvasChanged`; scheduled/manual/missed runs, one global agent-run semaphore, một queued run/automation, interval coalescing và `nextRunUtc` tính khi run bắt đầu.
- **FR-006**: `AutomationRun`/store cap output 20k, status/trigger/timestamps/session links/`excludedTools`; app close không chạy bù, `once` skipped+disable, interval skipped+future nextRun; queued/running khi đóng được reconcile `skipped` có completedUtc, không resume/duplicate.
- **FR-007**: `/automations` có project selector và UI create/enable/disable/delete/run now/history; AgentChat skill selector; `delegate_task` bị loại khỏi automation và được audit trong `excludedTools`; lỗi skill hiển thị rõ.
- **FR-008**: `defaultTask` chỉ prefill/fallback cho automation task trống; effective task phải non-empty và không được dùng cho interactive chat.
- **FR-009**: Evidence unit/integration tests + real model scheduled run, không screenshot.

### Key Entities

- **SkillDefinition**: id/name/description/version/tools/defaultTask + instructions content.
- **AutomationDefinition**: id/name/ownerSessionId/skillId/task/scheduleType/atUtc/intervalSeconds/enabled/nextRunUtc/lastRunUtc/timestamps.
- **AutomationRun**: id/automationId/ownerSessionId/sessionId/skillId/trigger/status/output/error/excludedTools/started/completed.

## Success Criteria *(mandatory)*

- **SC-001**: Toàn bộ test cũ + mới pass; Windows/Linux builds 0 error.
- **SC-002**: Enabled skill thay đổi instructions/tools đúng; invalid skill bị chặn và persisted selection khôi phục.
- **SC-003**: `once` và interval chạy đúng lịch, không parallel/backlog; Run now lúc bận báo lỗi; missed schedules và queued/running khi đóng không gọi model và được ghi skipped.
- **SC-004**: Real model hoàn thành một scheduled run với artifact session/run log; run history và disabled/deleted states khôi phục đúng.
- **SC-005**: OCR Delegate/security review không còn Important mở; evidence artifacts đầy đủ.

## Builder Check Resolutions

- **Project scope**: manager quét mọi project; `/automations` có project selector; background canvas load riêng và `CanvasChanged` cho UI reload.
- **delegate_task**: chỉ interactive agent; automation loại tool này và ghi `excludedTools`, không thay đổi M5.1 ownership.
- **Contention**: một queued run/automation, interval coalescing, Run now lúc bận báo lỗi, interactive Send chờ global semaphore; nextRunUtc tính khi run bắt đầu.
- **Shutdown**: queued/running chuyển `skipped` có completedUtc, không resume và không duplicate missed run; once disable, interval lên lịch lại.
- **defaultTask**: chỉ prefill/fallback cho automation, effective task non-empty; không dùng cho interactive chat.

## Assumptions & Constraints

- Local LLM OpenAI-compatible hỗ trợ function calling; `IChatClient` vẫn dùng tuần tự toàn app.
- Skill files là dữ liệu do user quản lý trong workspace, không phải trusted executable code.
- Automation chỉ chạy trong process desktop; không đảm bảo run khi app đóng hoặc sleep.
- Mọi file đi qua workspace guards; không tạo worktree mới; branch `009-m5-2-skills-automation`.
