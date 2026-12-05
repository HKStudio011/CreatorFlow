# Tasks: M5.1 — Storyboard qua `delegate_task`

**Input**: [spec.md](./spec.md), [plan.md](./plan.md)

**Tests**: TDD từng task; evidence **không screenshot** — delegation/storyboard/canvas JSON + acceptance log + verification data.

## Phase 1: Storyboard và delegation Core

- [x] **T001 Storyboard parser/store** — model/status/parser/store; JSON thuần/fenced, 1–12 shots, duration 0.1–60, shotOrder, latest pending và stale lifecycle.
- [x] **T002 Delegation model/store** — purpose/status/record/store, CountForMessage, parent metadata; child sessions bị ẩn khỏi normal list.
- [x] **T003 AgentDelegationService** — child runtime/session, read-only tools, 2/message, 1 active/parent, timeout 120s, output 20k, validation + repair + audit.
- [x] **T004 Parent delegate_task** — DelegateTools, purpose mapping, runtime optional system instruction, AgentChat tool registration.

**Checkpoint**: parent tool loop gọi được child có budget và storyboard validation trước tool result.

## Phase 2: Apply và UI

- [x] **T005 Shot apply** — `CanvasNodeType.Shot`, metadata/signature/widget; Apply thay nhóm Shot, chain edges, giữ node khác, block invalid/stale/double Apply.
- [x] **T006 AgentChat UI** — Delegation activity + report/error, latest pending preview, Apply/Cancel persist, reload đúng, child sessions ẩn.

**Checkpoint**: user có thể preview và Apply storyboard mà không để child tự mutate canvas.

## Phase 3: Acceptance và convergence

- [x] **T007 Real model evidence** — parent tự delegate tạo 3 shots phố cổ; Apply 3 nodes + 2 edges; lưu delegation/storyboard/canvas/log/verification artifacts.
- [x] **T008 Verify + review + commit** — full suite, npm, Windows/Linux tuần tự; OCR Delegate + focused security review; fix Important và working tree sạch.
  - **PASS 2026-12-06:** 224/224 tests, npm + Windows/Linux builds 0/0; preview lifecycle fix `29c43e3` được scoped re-review ADDRESSED; không còn Important mở.

## Dependencies

- T001 + T002 → T003 → T004 → T005 → T006 → T007 → T008.
- T001/T002 có thể song song với điều kiện không đổi interface ngoài plan.

## Notes

- Không nested/parallel delegation, write tools cho child, Skills/Automation/MCP hoặc màn hình audit toàn project.
- Không tạo worktree; làm trên branch `008-m5-storyboard-delegation`.
- Interface bắt buộc và test values: [plan.md](./plan.md).
