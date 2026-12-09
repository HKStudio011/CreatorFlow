# Tasks: M5.3 — MCP Client

**Input**: [spec.md](./spec.md), [plan.md](./plan.md)

**Tests**: TDD từng task; real stdio + Streamable HTTP test server; evidence không screenshot và không chứa secrets.

## Phase 1: Foundation — configuration và dual-transport connections

- [x] T001 Implement global MCP config/validation/tool identity in `CreatorFlow.Core/Mcp/`, `CreatorFlow.Core/Workspace/AppSettings.cs` and `CreatorFlow.Test/McpConfigurationTests.cs`.
- [x] T002 [US1] Add SDK 2.4.1 sessions, `CreatorFlow.McpTestServer/`, discovery manager and both transport contract tests in `CreatorFlow.Core/Mcp/` and `CreatorFlow.Test/Mcp/`.

**Checkpoint**: cả stdio và HTTP initialize/discover/call `echo` thành công; HTTP không SSE fallback và production không reference test server/ASP.NET.

## Phase 2: Permissions, audit và lifecycle

- [x] T003 [US2] Implement policy-wrapped tools, interactive/Automation snapshots, bounded results and redacted audit in `CreatorFlow.Core/Mcp/` with `CreatorFlow.Test/McpPolicyToolTests.cs`, `McpToolGatewayTests.cs` and `McpCallAuditStoreTests.cs`.
- [x] T004 [US5] Harden reload, timeout/disconnect isolation, curated stdio environment and owned-process disposal in `CreatorFlow.Core/Mcp/` and `CreatorFlow.Test/Mcp/McpLifecycleTests.cs`.

**Checkpoint**: server/tool OFF và mid-run disable đều chặn invocation; secrets không lộ; timeout/disconnect/dispose không treo run hoặc sót process.

## Phase 3: Agent và Automation integration

- [x] T005 [US3] Merge MCP tools into interactive parent in `CreatorFlow.Core/Agents/AgentTooling.cs` and `CreatorFlow.UI/Components/Canvas/AgentChat.razor`; register services in both `CreatorFlow.App/MauiProgram.cs` and `CreatorFlow.App.Linux/MauiProgram.cs`; preserve child exclusion.
- [x] T006 [US4] Add namespaced MCP ids to skill manifests and skill-scoped Automation in `CreatorFlow.Core/Skills/`, `CreatorFlow.Core/Automations/AutomationManager.cs` and existing focused tests.

**Checkpoint**: parent dùng globally enabled tools, child có 0 MCP tools, Automation chỉ dùng skill intersection và fail trước model khi required tool unavailable.

## Phase 4: UI, host lifecycle và real acceptance

- [x] T007 [US1] Add `/mcp` management UI in `CreatorFlow.UI/Components/Pages/Mcp.razor(.css)`, navigation and bounded shutdown hooks in `CreatorFlow.App/` and `CreatorFlow.App.Linux/`.
- [x] T008 [US3] Create and run `specs/010-m5-3-mcp-client/run-real-acceptance.ps1` for both stdio and HTTP; save sanitized session/discovery/audit/log/verification artifacts under `specs/010-m5-3-mcp-client/evidence/`.

**Checkpoint**: user quản lý global servers/tools qua UI; real local model gọi `echo` thành công một lần trên từng transport và stdio process được dọn.

## Phase 5: Polish & convergence

- [ ] T009 Run full verification, whole-branch OCR Delegate + focused security review, fix/re-review findings and update `specs/010-m5-3-mcp-client/tasks.md`, `checklists/requirements.md` and `docs/reviews/2026-12-07-m5-3-ocr-delegate-review.md`.
  - **OPEN 2026-12-08:** 477/477 tests và builds PASS; F02/F03/null-entry/M01 đã đóng. F01 còn race start→publish→abort có thể để stdio root/child sống sau host exit. Cần synchronized publication/abort hoặc post-publication recheck + forced-interleaving regression. User đã chọn merge với residual này.

## Phase 6: F01 — OS-enforced process ownership

- [ ] T010 Implement `IOwnedProcess` + Windows Job/HandleList native launcher in `CreatorFlow.Core/Mcp/Processes/` with smoke/stdio/quoting tests in `CreatorFlow.Test/Mcp/WindowsOwnedProcessTests.cs` and `WindowsCommandLineTests.cs`.
- [ ] T011 Prove real host-death, nested-job and handle isolation in `CreatorFlow.McpTestServer/` and `CreatorFlow.Test/Mcp/{WindowsOwnedProcessTests,WindowsHostDeathTests}.cs`.
- [ ] T012 Integrate `IOwnedProcess` into `CreatorFlow.Core/Mcp/DirectStdioClientTransport.cs` and completion-safe lifecycle paths with regressions in `CreatorFlow.Test/Mcp/`.
- [ ] T013 Implement Linux `setsid`/`setpriv` fail-fast launcher in `CreatorFlow.Core/Mcp/Processes/` and `CreatorFlow.Test/Mcp/LinuxProcessLauncherTests.cs`.
- [ ] T014 Run full DEFAULT verification, fresh dual-transport acceptance, whole-branch/native security review and close F01 in `specs/010-m5-3-mcp-client/` and `docs/reviews/2026-12-07-m5-3-ocr-delegate-review.md`.

**Checkpoint**: Windows host-death không còn root/descendants sống sót; Linux thiếu prerequisites fail-fast; T009/SC-006 chỉ được đóng sau independent review.

## Dependencies & Execution Order

- T001 → T002 → T003 → T004 → T005 → T006 → T007 → T008 → T009 → T010 → T011 → T012 → T013 → T014.
- Không dispatch implementation song song vì các interfaces và connection state được xây tuần tự.
- Mỗi task phải red-green, chạy full suite theo plan và qua OCR Delegate gate trước task tiếp theo.
- Nếu source thay đổi sau T008, T009 phải quyết định và ghi rõ việc chạy lại real acceptance.

## Independent Story Tests

- **US1**: T002 contract theory chạy cùng tool contract trên stdio/http; T007 exposes validated management flow.
- **US2**: T003 proves global two-level controls, new-tool OFF, preference restore và mid-run deny.
- **US3**: T005 proves parent merge/child exclusion; T008 proves real model call trên cả hai transports.
- **US4**: T006 proves skill intersection, no-skill zero-MCP và fail-closed trước model.
- **US5**: T004/T007 prove failure isolation, bounded timeout/cancellation và owned-process cleanup.

## Implementation Strategy

- **MVP kỹ thuật**: T001–T003 — dual-transport discovery/call với global policy và audit.
- **Agent-usable increment**: thêm T004–T005 — interactive parent dùng được tools an toàn trong app lifecycle.
- **Complete feature**: T006–T009 — Automation, UI, real evidence và final review.

## Notes

- Không MCP Server/A2A/legacy SSE/OAuth/resources/prompts trong feature này.
- Không tạo worktree; làm trên branch `010-m5-3-mcp-client`.
- Exact interfaces, values, test commands và commit messages: [plan.md](./plan.md).
