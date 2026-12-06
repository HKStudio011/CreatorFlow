# M5.2 Declarative Skills & In-app Automation Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** User tạo/chọn declarative skills cho parent agent và chạy chúng theo lịch one-shot/interval chỉ khi app mở, có concurrency guard và run history.

**Architecture:** Core có SkillLibrary/InstructionsBuilder, AutomationStore và AutomationManager quét mọi project. Manager dùng một global agent-run semaphore, load canvas riêng và phát CanvasChanged. AgentChat/Automations UI chỉ chọn cấu hình và gọi manager; host start manager một lần.

**Tech Stack:** .NET 10/C#, Microsoft.Extensions.AI, System.Text.Json, xunit v3, Razor/Blazor, local OpenAI-compatible LLM.

**Spec:** [spec.md](./spec.md) — design đã được user duyệt 2026-12-06.

## Global Constraints

- Core net10.0 thuần; identifiers tiếng Anh + XML doc theo style hiện tại; docs/UI Việt.
- Tối đa 32 skills/project; instructions ≤64KiB; id `a-z0-9-`; `AgentInstructions.Parent` luôn đứng đầu, skills sort theo id.
- Allowed tools chỉ: `create_text_node`, `update_text_node`, `get_canvas_summary`, `read_workspace_file`, `write_workspace_file`, `remember`, `recall`, `delegate_task`.
- `delegate_task` bị loại khỏi automation và được ghi trong `excludedTools`.
- `once`: atUtc tương lai khi tạo; `interval >=60s`; nextRunUtc tính khi run bắt đầu; Run now lúc bận báo lỗi.
- Một global agent-run lock, một queued run/automation, interval coalescing; interactive Send dùng chung lock.
- App đóng: once skipped+disable, interval skipped+future nextRun; queued/running reconcile skipped có completedUtc, không resume/duplicate.
- `defaultTask` chỉ prefill/fallback cho automation; output/error cap 20,000 ký tự; không auto Apply/export.
- Evidence không screenshot; không tạo worktree; `npm run build` trước `dotnet build`; test bằng `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj`.

## Review Focus

- Interactive Send và scheduled run tranh lock → không có hai model calls/canvas mutations song song (T004/T006).
- Interval bị chậm bởi lock → coalesce một queued run, nextRunUtc tính từ actual start, không backlog (T004).
- App đóng lúc queued/running → skipped có completedUtc, không resume và không thêm missed run trùng (T004).
- `delegate_task` trong skill → interactive được dùng, automation loại và audit excludedTools (T002/T004).
- Background run cho project đang mở → CanvasChanged khiến UI reload, không giữ diagram cũ (T006).
- `defaultTask` rỗng ở form → fallback skill defaultTask; cả hai rỗng → reject trước save (T001/T003).

---

### Task 1: Skill model, library và instructions builder

**Files:**
- Create: `CreatorFlow.Core/Skills/{SkillDefinition,SkillLibrary,SkillInstructionsBuilder}.cs`
- Modify: `CreatorFlow.Core/Agents/AgentSession.cs`
- Test: `CreatorFlow.Test/SkillLibraryTests.cs`, `SkillInstructionsBuilderTests.cs`

**Interfaces:**
- `SkillDefinition { Id, Name, Description, Version, Tools, DefaultTask, Instructions }`.
- `SkillLibrary(IWorkspaceFiles).ListAsync()/LoadAsync(id)`.
- `SkillInstructionsBuilder.BuildInstructions(IEnumerable<SkillDefinition>)` và `BuildTools(IEnumerable<SkillDefinition>)`.
- `AgentSession.EnabledSkillIds` mặc định list rỗng.

- [ ] **Step 1 — RED:** load hợp lệ, duplicate id, unknown tool, >32 skills, >64KiB, bad id → lỗi rõ file/reason; BuildInstructions Parent đứng đầu + skills theo id; BuildTools union theo known-tool order; EnabledSkillIds round-trip và legacy null-safe.
- [ ] **Step 2 — chạy focused tests**, xác nhận FAIL do thiếu implementation.
- [ ] **Step 3 — implement:** JSON schema validation + instructions UTF-8 text, no code execution; builder deterministic và null-safe.
- [ ] **Step 4 — focused + full suite**, xác nhận GREEN.
- [ ] **Step 5 — commit `feat(m5): add declarative skill library and builder`.**

### Task 2: Skill tooling trong AgentRuntime/AgentChat

**Files:**
- Create: `CreatorFlow.Core/Agents/AgentTooling.cs`
- Modify: `CreatorFlow.UI/Components/Canvas/AgentChat.razor`, `studio-dark.css`
- Test: `CreatorFlow.Test/AgentToolingTests.cs`

**Interfaces:**
- `AgentTooling.CreateTools(CanvasTools, WorkspaceTools, MemoryTools, DelegateTools?, IEnumerable<string> allowedTools) → List<AITool>` map đúng tên từ Global Constraints.
- AgentChat load/enable skills và gọi `BuildInstructions/BuildTools`.

- [ ] **Step 1 — RED:** mỗi allowed tool map đúng method/name; unknown rejected; không DelegateTools thì delegate_task bị loại; selector selection được lưu vào session.
- [ ] **Step 2 — chạy test**, xác nhận FAIL.
- [ ] **Step 3 — implement:** registry dùng chung thay cho thủ công, multi-select UI theo id order, gửi instructions đã build và tool subset; không chọn skill giữ behavior cũ.
- [ ] **Step 4 — focused + full suite + UI build**, xác nhận GREEN.
- [ ] **Step 5 — commit `feat(m5): enable skills in parent agent`.**

### Task 3: Automation model, validation và stores

**Files:**
- Create: `CreatorFlow.Core/Automations/{AutomationScheduleType,AutomationDefinition,AutomationValidator,AutomationStore,AutomationRunTrigger,AutomationRunStatus,AutomationRun,AutomationRunStore}.cs`
- Test: `CreatorFlow.Test/AutomationStoreTests.cs`

**Interfaces:**
- `AutomationDefinition` đúng fields trong spec; `AutomationStore.List/Save/Load/Delete`.
- `AutomationValidator.ValidateAndNormalize(definition, fallbackTask, now)` set nextRunUtc, enforce once future, interval ≥60, owner/skill/effective task non-empty.
- `AutomationRun` + trigger/status và store cap output/error 20k.

- [ ] **Step 1 — RED:** once past/future, interval 59/60, fallback task, missing owner/skill; round-trip enable/nextRun/lastRun; run trigger/status/excludedTools/cap; delete definition giữ run history.
- [ ] **Step 2 — chạy test**, xác nhận FAIL.
- [ ] **Step 3 — implement stores atomic `automations/` và `automationRuns/`, validation normalize deterministic.
- [ ] **Step 4 — focused + full suite**, xác nhận GREEN.
- [ ] **Step 5 — commit `feat(m5): add automation definitions and run stores`.**

### Task 4: AutomationManager scheduling, concurrency và reconciliation

**Files:**
- Create: `CreatorFlow.Core/Automations/AutomationManager.cs`
- Test: `CreatorFlow.Test/AutomationManagerTests.cs`

**Interfaces:**
- `AutomationManager(ProjectStore, IChatClient)` với `Start()`, `RunNowAsync(definition)`, `AcquireAgentRunLockAsync(ct) → Task<IDisposable>`, `CanvasChanged(projectName)` event.
- Internal scheduler tick seam cho tests; production tick 1s.

- [ ] **Step 1 — RED:** once chạy đúng hạn rồi disable; interval nextRun tính từ actual start; queued coalescing; Run now lúc bận không tạo record; global lock ngăn hai model calls; once/interval quá khứ → missed skipped; queued/running khi đóng → skipped completedUtc, không duplicate.
- [ ] **Step 2 — chạy test**, xác nhận FAIL.
- [ ] **Step 3 — implement:** idempotent Start quét mọi project, background canvas load/save, session/run audit, `excludedTools`, global lock + lease, startup reconciliation và graceful cancel.
- [ ] **Step 4 — focused + full suite**, xác nhận GREEN và không có missed resume/backlog.
- [ ] **Step 5 — commit `feat(m5): add bounded automation manager`.**

### Task 5: Automations page và navigation

**Files:**
- Create: `CreatorFlow.UI/Components/Pages/{Automations.razor,Automations.razor.css}`
- Modify: `CreatorFlow.UI/Components/Layout/NavMenu.razor`

**Interfaces:**
- `/automations` có project selector và dùng AutomationManager/stores.

- [ ] **Step 1:** form name/owner/skill/task/scheduleType/atUtc/interval; defaultTask prefill/fallback; validation lỗi hiển thị rõ.
- [ ] **Step 2:** list definitions với enable/disable/delete/run now; Run now lúc bận báo lỗi, không tạo record.
- [ ] **Step 3:** run history hiển thị trigger/status/output/error/excludedTools; Studio Dark responsive.
- [ ] **Step 4 — npm + app build**, xác nhận 0 error.
- [ ] **Step 5 — commit `feat(m5): add automation management ui`.**

### Task 6: Host lifecycle, interactive lock và canvas synchronization

**Files:**
- Modify: `CreatorFlow.App/MauiProgram.cs`, `CreatorFlow.App.Linux/MauiProgram.cs`, `CreatorFlow.UI/Components/Canvas/AgentChat.razor`

**Interfaces:**
- `AcquireAgentRunLockAsync` lease từ T004; `CanvasChanged` event.

- [ ] **Step 1:** đăng ký singleton cả 2 host và Start một lần sau Build; process close chỉ cancel tại process.
- [ ] **Step 2:** interactive Send giữ lease suốt streaming để không vượt automation lock; error phải release trong finally.
- [ ] **Step 3:** AgentChat subscribe CanvasChanged cho project hiện tại, load lại Nodes/Edges rồi OnChanged; unsubscribe Dispose; stale project event bị bỏ qua.
- [ ] **Step 4 — npm + Windows/Linux builds tuần tự**, xác nhận 0 error.
- [ ] **Step 5 — commit `feat(m5): integrate automation lifecycle and canvas sync`.**

### Task 7: Real scheduled acceptance và evidence

**Files:**
- Create: `specs/009-m5-2-declarative/evidence/`

- [ ] **Step 1:** tạo skill hợp lệ chỉ cho `create_text_node` với defaultTask tạo đúng một text node; tạo `once` vài giây trong tương lai.
- [ ] **Step 2:** Start manager thật với local LLM, chờ run done; assert không gọi trước hạn, một run duy nhất, automation disable, `delegate_task` nằm trong excludedTools nếu skill có tool này.
- [ ] **Step 3:** lưu `skill.json`, `automation.json`, `run.json`, `agent-session.json`, `canvas.json`, `acceptance.log`, `verification.json`; force-add log.
- [ ] **Step 4 — commit `test(m5): add real scheduled skill run evidence`.**

### Task 8: Full verification, OCR Delegate review và convergence

**Files:**
- Modify: `specs/009-m5-2-declarative/{tasks.md,checklists/requirements.md}`
- Create: `docs/reviews/2026-12-06-m5-ocr-delegate-review.md`

- [ ] **Step 1:** full suite + npm + Windows/Linux builds tuần tự; ghi kết quả.
- [ ] **Step 2:** whole-branch OCR Delegate + focused security review (scheduler race, lock lease, read/write scope, missed/shutdown, output cap); fix Important bằng regression tests.
- [ ] **Step 3:** cập nhật checklist/tasks/ledger; commit review/convergence; working tree sạch.
