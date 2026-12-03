# Tasks: M2 — AI Agent trên canvas

**Input**: Design documents from `/specs/005-m2-ai-agent/`
**Prerequisites**: [plan.md](./plan.md), [spec.md](./spec.md)

**Tests**: Unit test tools/session/runtime (fake IChatClient). Evidence **không screenshot** — test + artifact log chat thật + user xác nhận.

## Format: `[ID] [P?] [Story] Description`

---

## Phase 1: Core — sessions + tools

### Task 1: T001 Session model + store

- [ ] T001 `AgentSession`/`AgentMessage` + `AgentSessionStore`: load/save/list/rename/delete `agents/<id>.json` trong project (qua `IWorkspaceFiles`), message có role/content/timestampUtc.

### Task 2: T002 Canvas tools

- [ ] T002 `CanvasTools` (AIFunction): `get_canvas_summary` (id/type/nội dung tóm tắt/edges), `create_text_node` (nội dung + vị trí), `update_text_node` (id + nội dung mới) — validate tham số, trả lỗi rõ khi sai.

### Task 3: T003 Workspace + memory tools

- [ ] T003 `WorkspaceTools`: `read_workspace_file`, `write_workspace_file` (qua IWorkspaceFiles, giữ guard); `MemoryTools`: `remember`/`recall` vào `memory.json`.

### Task 4: T004 [P] Test tools (RED trước)

- [ ] T004 `AgentTests.cs`: session roundtrip/list/rename/delete; create/update text node đúng trong CanvasDocument; workspace read/write + path guard; memory remember/recall qua 2 phiên. Viết test TRƯỚC implementation, xem FAIL rồi code.

**Checkpoint**: US2/US3/US4 phần tools pass unit test.

---

## Phase 2: Runtime + LLM client

### Task 5: T005 AgentRuntime với fake client

- [ ] T005 `AgentRuntime.SendAsync`: gửi message → streaming từ `IChatClient` → lưu user+assistant messages vào session file; hỗ trợ tool call loop (FunctionInvokingChatClient hoặc tự xử lý); lỗi mạng → báo rõ trong session (không crash). Test bằng **fake IChatClient** (trả text cố định + tool call mẫu).

### Task 6: T006 OpenAI client thật + cấu hình

- [ ] T006 Tạo `IChatClient` thật từ `AppSettings` (`llmBaseUrl`, optional `llmApiKey`) bằng adapter `Microsoft.Extensions.AI.OpenAI`; DI đăng ký factory trong 2 host; webFetch/webSearch mặc định TẮT.

---

## Phase 3: UI chat trong canvas

### Task 7: T007 AgentChat.razor

- [ ] T007 Panel chat trong trang canvas: chọn/tạo/đổi tên/xóa phiên; gửi message; hiển thị streaming response; lỗi mạng hiển thị rõ; agent tạo node → canvas cập nhật (share `CanvasDocument` với trang canvas).

### Task 8: T008 Acceptance với model local thật

- [ ] T008 Với server local của user (hỏi baseUrl thật): gửi chat, nhận response, ra lệnh tạo node text → node xuất hiện trên canvas + `canvas.json` có node. Ghi **log cuộc hội thoại** vào `specs/005-m2-ai-agent/evidence/chat-log.md` (không screenshot).

---

## Phase 4: Evidence + commit

### Task 9: T009 Verify + evidence

- [ ] T009 Full suite pass (57 + mới); build 2 host 0 error; `npm run build` trước; ghi `specs/005-m2-ai-agent/evidence/test-results.txt` + `run-notes.md` + `chat-log.md` (nếu T008 xong).

### Task 10: T010 Commit

- [ ] T010 Commit theo nhóm (core+test / runtime+ui / evidence), message tiếng Việt.

---

## Dependencies

- T001 → T002/T003 → T004 (TDD).
- T005 sau T001–T004; T006 sau T005; T007 sau T006; T008 sau T007.
- T009/T010 cuối.

## Notes

- Model local tool calling: nếu model user không hỗ trợ, vẫn chat được; acceptance tool-call sẽ ghi rõ model đã dùng.
- Không sub-agent/automations/MCP trong M2.
