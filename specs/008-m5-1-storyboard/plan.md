# M5.1 Storyboard qua `delegate_task` Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Parent agent giao task cho child agent qua `delegate_task`, sinh storyboard có preview/apply và audit/budget rõ ràng.

**Architecture:** Core có StoryboardParser/Store, DelegationStore và AgentDelegationService dùng cùng IChatClient nhưng session riêng. Child chạy tuần tự với read-only tools; Apply service mới được thay Shot trên canvas. AgentChat chỉ render activity/preview và gọi Apply/Cancel.

**Tech Stack:** .NET 10/C#, Microsoft.Extensions.AI, System.Text.Json, xunit v3, Razor/Blazor, local OpenAI-compatible LLM.

**Spec:** [spec.md](./spec.md) — design đã được user duyệt 2026-12-05.

## Global Constraints

- Core net10.0 thuần; one-way App → UI → Core; identifiers tiếng Anh + XML doc theo style hiện tại.
- `delegate_task(task, purpose, repairOf?)`; tối đa 2 delegation/parent user message, 1 active/parent, timeout 120s, output 20,000 ký tự.
- Child chỉ `get_canvas_summary`, `read_workspace_file`, `recall`; không write/remember/delegate/nested/parallel.
- Storyboard 1–12 shots; required title/description/prompt; duration finite 0.1–60s; validate trước tool result.
- Delegation chỉ pending/running/done/error/timeout; draft pending/invalid/applied/cancelled/stale. Một pending mới nhất/parent session.
- Apply thay Shot nodes + edges liên quan, giữ mọi node khác; không Apply khi invalid/stale/already applied/cancelled.
- Evidence không screenshot; không tạo worktree; `npm run build` trước `dotnet build`; test bằng `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj`.

## Review Focus

- Delegation thứ ba cùng `ParentMessageUtc` → trả lỗi budget và không tạo session/record mới (T003).
- Child response fenced/invalid/quá 12 shots → validationErrors trả ngay cho parent, canvas không đổi (T001/T003/T005).
- Draft cũ sau repair/new draft → `stale`, Apply bị từ chối; reload chỉ thấy pending mới nhất (T001/T006).
- Child timeout hoặc report >20k → status timeout/error có audit, parent không treo (T003).
- Canvas có Shot cũ + asset/text nodes → Apply chỉ xóa Shot và edges liên quan, node khác không mất (T005).

---

### Task 1: Storyboard model, parser và store

**Files:**
- Create: `CreatorFlow.Core/Storyboard/{StoryboardShot,StoryboardDraft,StoryboardStatus,StoryboardParser,StoryboardStore}.cs`
- Test: `CreatorFlow.Test/StoryboardParserTests.cs`, `StoryboardStoreTests.cs`

**Interfaces:**
- Produces: `StoryboardShot { Title, Description, Prompt, DurationSeconds, ShotOrder }`.
- Produces: `StoryboardDraft { Id, DelegationId, ParentSessionId, Title, Shots, ValidationErrors, Status, SupersededById, CreatedUtc, AppliedUtc, CancelledUtc, StaleUtc }`.
- Produces: `StoryboardParser.Parse(string delegationId, string parentSessionId, string content) → StoryboardDraft`.
- Produces: `StoryboardStore(IWorkspaceFiles)` với Save/Load/ListByParent/GetLatestPending/MarkStaleExcept.

- [ ] **Step 1 — RED:** JSON thuần/fenced → pending và shotOrder 0..n-1; 0/13 shots, missing fields, NaN/0/>60 duration → invalid với errors; round-trip và latest pending; draft mới làm draft cũ stale.
- [ ] **Step 2 — chạy filter StoryboardParserTests|StoryboardStoreTests**, xác nhận FAIL do thiếu implementation.
- [ ] **Step 3 — implement tối thiểu:** parser bỏ field ngoài schema, gán order theo array, store atomic `storyboards/<id>.json`, GetLatestPending chỉ một bản mới nhất.
- [ ] **Step 4 — chạy lại focused + full suite**, xác nhận GREEN.
- [ ] **Step 5 — commit `feat(m5): add storyboard parser and store`.**

### Task 2: Delegation model, store và child-session metadata

**Files:**
- Create: `CreatorFlow.Core/Agents/{DelegationPurpose,DelegationStatus,DelegationRecord,DelegationStore}.cs`
- Modify: `AgentSession.cs`, `AgentSessionStore.cs`
- Test: `CreatorFlow.Test/DelegationStoreTests.cs`, `AgentTests.cs`

**Interfaces:**
- Produces: `DelegationPurpose { General, Storyboard }`; `DelegationStatus { Pending, Running, Done, Error, Timeout }`.
- Produces: `DelegationRecord` đúng fields trong spec; `DelegationStore.CountForMessage/ListByParent/Save/Load`.
- `AgentSession.ParentSessionId` nullable; normal ListAsync chỉ trả parent sessions.

- [ ] **Step 1 — RED:** round-trip purpose/repairOf/status/report/timestamps; CountForMessage tách hai `ParentMessageUtc`; child có ParentSessionId bị ẩn khỏi ListAsync nhưng LoadAsync vẫn đọc được.
- [ ] **Step 2 — chạy test**, xác nhận FAIL.
- [ ] **Step 3 — implement model/store atomic `delegations/<id>.json` và metadata nullable tương thích JSON cũ.
- [ ] **Step 4 — chạy focused + full suite**, xác nhận GREEN.
- [ ] **Step 5 — commit `feat(m5): add delegation store and session metadata`.**

### Task 3: AgentDelegationService với budget, timeout và validation

**Files:**
- Create: `CreatorFlow.Core/Agents/AgentDelegationService.cs`
- Test: `CreatorFlow.Test/AgentDelegationServiceTests.cs`

**Interfaces:**
- Consumes: T001/T002 + existing AgentRuntime/CanvasTools/WorkspaceTools/MemoryTools.
- Produces: `AgentDelegationService(IWorkspaceFiles files, CanvasDocument document, IChatClient chatClient, AgentSessionStore sessions, DelegationStore delegations, StoryboardStore storyboards)`.
- Produces: `DelegateAsync(AgentSession parent, string task, DelegationPurpose purpose, string? repairOf, CancellationToken ct) → DelegationRecord`.

- [ ] **Step 1 — RED:** child được session mới + system/user messages; chỉ read-only tool names; lần 3 bị reject không tạo file; purpose storyboard parse ngay và trả validationErrors; repair làm draft cũ stale; report >20k bị cắt; timeout → status Timeout.
- [ ] **Step 2 — chạy test**, xác nhận FAIL.
- [ ] **Step 3 — implement:** dùng last user TimestampUtc cho budget, `SemaphoreSlim` per parent, linked timeout 120s, AgentRuntime cho child, save pending/running/done/error/timeout và storyboard draft trước return.
- [ ] **Step 4 — chạy focused + full suite**, xác nhận GREEN và child không có write/delegate tools.
- [ ] **Step 5 — commit `feat(m5): add bounded agent delegation service`.**

### Task 4: Parent `delegate_task` và system instruction

**Files:**
- Create: `CreatorFlow.Core/Agents/{DelegateTools,AgentInstructions}.cs`
- Modify: `AgentRuntime.cs`, `CreatorFlow.UI/Components/Canvas/AgentChat.razor`
- Test: `CreatorFlow.Test/AgentRuntimeTests.cs`, `DelegateToolsTests.cs`

**Interfaces:**
- Produces: `DelegateTools(AgentDelegationService service, AgentSession parent).DelegateTask(string task, string purpose, string? repairOf) → Task<string>` trả JSON DelegationRecord camelCase.
- `AgentRuntime.SendAsync(..., string? systemInstructions = null, CancellationToken ct = default)` prepend system message không persist transient instruction.

- [ ] **Step 1 — RED:** purpose storyboard/general map đúng, invalid purpose báo lỗi; system instruction xuất hiện trước history nhưng không được thêm vào `session.Messages`; AgentChat đăng ký `delegate_task`.
- [ ] **Step 2 — chạy test**, xác nhận FAIL.
- [ ] **Step 3 — implement:** wrapper/service call, AgentInstructions hướng dẫn bắt buộc storyboard delegate + repair khi invalid, runtime optional system message và tool registration.
- [ ] **Step 4 — focused + full suite + UI build**, xác nhận GREEN.
- [ ] **Step 5 — commit `feat(m5): expose delegate_task to parent agent`.**

### Task 5: Shot node và StoryboardApplyService

**Files:**
- Modify: `CanvasNodeType.cs`, `CanvasNodeData.cs`, `CanvasSignature.cs`, `CanvasNodeModel.cs`, `CanvasNodeWidget.razor`
- Create: `CreatorFlow.Core/Storyboard/StoryboardApplyService.cs`
- Test: `CreatorFlow.Test/StoryboardApplyServiceTests.cs`, `CanvasStoreTests.cs`, `CanvasSignatureTests.cs`

**Interfaces:**
- `CanvasNodeType.Shot`; data `ShotTitle`, `DurationSeconds?`, `ShotOrder?`.
- `StoryboardApplyService.Apply(StoryboardDraft draft, CanvasDocument document, CanvasStore store) → IReadOnlyList<CanvasNode>`.

- [ ] **Step 1 — RED:** Apply pending tạo nodes x=80+i*320,y=80 và chain edges; Shot cũ bị thay nhưng text/asset + edges giữa chúng giữ nguyên; invalid/stale/applied/cancelled throw; signature đổi khi title/duration/order đổi; round-trip enum/fields.
- [ ] **Step 2 — chạy test**, xác nhận FAIL.
- [ ] **Step 3 — implement:** model fields + apply atomic in-memory (UI save qua CanvasStore), widget hiển thị title/description/duration.
- [ ] **Step 4 — focused + full suite + UI build**, xác nhận GREEN.
- [ ] **Step 5 — commit `feat(m5): apply storyboard shots to canvas`.**

### Task 6: AgentChat preview/Apply/Cancel và Delegation activity

**Files:**
- Modify: `AgentChat.razor`, `CreatorFlow.UI/wwwroot/studio-dark.css` hoặc scoped CSS mới phù hợp.

**Interfaces:**
- Consumes: T001/T002/T004/T005 stores/services.

- [ ] **Step 1:** sau Send và khi mở project, load Delegation activity theo parent và latest pending storyboard; preview hiển thị title/shots/duration/errors.
- [ ] **Step 2:** Apply gọi StoryboardApplyService + CanvasStore.SaveAsync + OnChanged; Cancel đánh dấu Cancelled; stale/invalid không có Apply; prevent double Apply.
- [ ] **Step 3:** `<details>` cho report/error của storyboard/general; normal dropdown không hiển thị child; reload giữ preview và activity.
- [ ] **Step 4 — npm build + app build + focused/full tests**, xác nhận GREEN.
- [ ] **Step 5 — commit `feat(m5): add delegation activity and storyboard preview ui`.**

### Task 7: Real model acceptance và evidence

**Files:**
- Create: `specs/008-m5-1-storyboard/evidence/`

- [ ] **Step 1:** harness dùng AppSettings thật, parent system instruction và `delegate_task`; yêu cầu storyboard 3 shots về một buổi sáng ở phố cổ. Không in API key.
- [ ] **Step 2:** parent phải tự gọi delegate, child tạo JSON hợp lệ; nếu không, điều chỉnh instruction trong cùng scope và rerun. Nếu vẫn không đạt, ghi blocker thay vì giả evidence.
- [ ] **Step 3:** Apply → 3 Shot nodes + 2 chain edges; lưu `delegation.json`, `storyboard.json`, `canvas.json`, `acceptance.log`, `verification.json`; force-add log bị gitignore.
- [ ] **Step 4 — commit `test(m5): add real storyboard delegation evidence`.**

### Task 8: Full verification, OCR Delegate review và convergence

**Files:**
- Modify: `specs/008-m5-1-storyboard/{tasks.md,checklists/requirements.md}`
- Create: `docs/reviews/2026-12-05-m5-ocr-delegate-review.md`

- [ ] **Step 1:** full suite + npm + Windows/Linux builds tuần tự; ghi kết quả.
- [ ] **Step 2:** whole-branch OCR Delegate + focused security review (nested calls, budget, read-only tools, workspace containment, output cap); fix Important bằng regression tests.
- [ ] **Step 3:** cập nhật checklist/tasks/ledger; commit review/convergence; xác nhận working tree sạch.
