# Tasks: M5.2 — Declarative Skills & In-app Automation

**Input**: [spec.md](./spec.md), [plan.md](./plan.md)

**Tests**: TDD từng task; evidence **không screenshot** — skill/automation/run/session/canvas JSON + acceptance log + verification data.

## Phase 1: Skills và automation Core

- [x] **T001 Skill library + builder** — model/store validation, 32 skills/64KiB/id rules, instructions Parent+sorted ids, tool union, EnabledSkillIds round-trip.
- [x] **T002 Agent tooling + skill selector** — `AgentTooling.CreateTools`, tool subset/name mapping, enabled skills persist và Parent instructions.
- [x] **T003 Automation definitions/stores** — once/interval validation, fallback defaultTask, run models/store cap 20k và history giữ khi delete.
- [x] **T004 AutomationManager** — quét mọi project, scheduled/manual/missed runs, global lock/lease, queued coalescing, nextRun actual start, shutdown reconciliation, excludedTools.

**Checkpoint**: skills nạp được và scheduler chạy đúng lịch, không parallel/backlog.

## Phase 2: UI và lifecycle

- [x] **T005 Automations page** — project selector, form create, enable/disable/delete/run now/history, defaultTask prefill, Studio Dark responsive.
- [x] **T006 Host + interactive lock + CanvasChanged** — singleton 2 hosts, interactive lease suốt streaming, UI reload canvas sau background run, Dispose unsubscribe.

**Checkpoint**: user quản lý skill/automation qua UI và background run không làm diagram cũ hoặc vượt lock.

## Phase 3: Acceptance và convergence

- [x] **T007 Real scheduled evidence** — skill create_text_node, once vài giây trong tương lai chạy đúng một lần rồi disable; excludedTools/session/canvas/run/log artifacts.
- [x] **T008 Verify + review + commit** — full suite, npm, Windows/Linux tuần tự; OCR Delegate + focused security review; fix Important và working tree sạch.
  - **PASS 2026-12-07:** 295/295 tests, npm + Windows/Linux builds 0/0; sáu findings và persistence race được fix tại `e2b3fec`, scoped re-review ADDRESSED; không còn Important mở.

## Dependencies

- T001 → T002 → T003 → T004 → T005 → T006 → T007 → T008.
- T001/T003 có thể chuẩn bị song song nhưng không dispatch implementation parallel.

## Notes

- Không assembly skills, cron, background service, parallel agent run, nested delegation, auto Apply/export.
- Không tạo worktree; làm trên branch `009-m5-2-skills-automation`.
- Interface và test values bắt buộc: [plan.md](./plan.md).
