# Tasks: M5.4 — Full Workflow MCP Server

**Input**: [spec.md](./spec.md), [plan.md](./plan.md)

**Tests**: TDD từng task; real external clients/network/provider evidence, không screenshots và không secrets.

## Phase 1: Settings, network và basic tools

- [x] T001 Implement MCP settings/project permissions/validation in `CreatorFlow.Core/ExternalMcp/`, `CreatorFlow.Core/Workspace/AppSettings.cs` and `CreatorFlow.Test/ExternalMcp/McpServerSettingsTests.cs`.
- [x] T002 [US1] Add authenticated Kestrel/MCP host in `CreatorFlow.McpServer/`, both host `MauiProgram.cs` and `CreatorFlow.Test/ExternalMcp/{McpServerHostTests,McpAuthMiddlewareTests}.cs`.
- [x] T003 [US2] Implement read-only tools and audit in `CreatorFlow.McpServer/ExternalMcpTools.cs`, `CreatorFlow.Core/ExternalMcp/ExternalCallAuditStore.cs` and `CreatorFlow.Test/ExternalMcp/McpReadToolsTests.cs`.
- [x] T004 [US2] Implement synchronized write tools in `CreatorFlow.Core/ExternalMcp/ExternalWriteService.cs` and `CreatorFlow.Test/ExternalMcp/McpWriteToolsTests.cs`.

**Checkpoint**: token/private network, project allowlist và read/write đúng scope, không có wildcard/public fallback.

## Phase 2: Tasks và workflow tools

- [x] T005 [US3] Add ExternalTask store/scheduler/cancel/reconciliation in `CreatorFlow.Core/ExternalMcp/` and `CreatorFlow.Test/ExternalMcp/ExternalTaskManagerTests.cs`.
- [x] T006 [US3] Add agent/delegation task tools in `CreatorFlow.Core/ExternalMcp/ExternalAgentService.cs` and `CreatorFlow.Test/ExternalMcp/ExternalAgentServiceTests.cs`.
- [x] T007 [US4] Add media/timeline task tools in `CreatorFlow.Core/ExternalMcp/{ExternalMediaService,ExternalTimelineService}.cs` and focused tests.
- [x] T008 [US5] Add external MCP allowlist/destructive gate in `CreatorFlow.Core/ExternalMcp/`, `CreatorFlow.Core/Mcp/McpServerDefinition.cs`, `McpToolGateway.cs` and `ExternalMcpToolServiceTests.cs`.

**Checkpoint**: full task types chạy đúng permission/lease/cancel/reconciliation; child/external MCP không vượt scope.

## Phase 3: UI và real acceptance

- [x] T009 [US6] Add `/mcp-server` management UI in `CreatorFlow.UI/Components/Pages/McpServer.razor(.css)`, `NavMenu.razor` and `McpServerPageRenderingTests.cs`.
- [x] T010 [US1][US2][US3][US4][US5][US6] Create and run `specs/011-m5-4-mcp-server/run-external-acceptance.ps1` with real loopback/private HTTPS clients, project/agent/delegation/media/timeline/external MCP evidence and sanitized artifacts.

**Checkpoint**: full workflow external round-trip với token, project permissions, media/MP4, external MCP và process cleanup.

## Phase 4: Convergence

- [x] T011 Run full DEFAULT verification, whole-branch OCR Delegate + focused security review, fix/re-review findings and update `specs/011-m5-4-mcp-server/` and `docs/reviews/2026-12-11-m5-4-ocr-delegate-review.md`.
  - **Convergence:** full DEFAULT **857/857 PASS**; certificate lifecycle race đã được sửa tại `6f900c8` bằng cách giữ `_lifecycleSync` xuyên rotation/`StartCoreAsync`, có deterministic regression `RotateCertificateAsync_ConcurrentStop_DoesNotRestartListener` và independent re-review **Approved**. npm và Windows/Linux builds PASS. Real remote ComfyUI cancellation vẫn **not exercised / not claimed**. Chi tiết: [final review](../../docs/reviews/2026-12-11-m5-4-ocr-delegate-review.md).

## Dependencies & Execution Order

- T001 → T002 → T003 → T004 → T005 → T006 → T007 → T008 → T009 → T010 → T011.
- Không implementation song song vì auth/task interfaces và shared lifecycle được xây tuần tự.
- Mỗi task red-green, full suite theo plan và qua OCR Delegate gate trước task tiếp theo.
- Nếu provider ComfyUI unavailable, T010 phải ghi needs-validation thay vì đánh dấu media acceptance PASS.

## Independent Story Tests

- **US1**: T001/T002/T010 prove token, private HTTPS, CIDR/host và rotation.
- **US2**: T003/T004 prove project read/write permissions và shared mutation lease.
- **US3**: T005/T006 prove async tasks, delegation bounds, cancel và startup reconciliation.
- **US4**: T007/T010 prove media asset và MP4 với provider thật khi sẵn sàng.
- **US5**: T008/T010 prove external allow/destructive gate và zero denied outbound calls.
- **US6**: T009/T010 prove management UI và recent audits không lộ secrets.

## Implementation Strategy

- **MVP kỹ thuật**: T001–T004 — authenticated server + project read/write.
- **Task-usable increment**: T005–T008 — async agent/delegation/media/timeline/external tools.
- **Complete feature**: T009–T011 — UI, full external evidence và final security convergence.

## Notes

- Không A2A, public REST task API, stdio server, public Internet, OAuth, arbitrary shell/workflow/FFmpeg/provider/process arguments.
- Không tạo worktree; làm trên branch `011-m5-4-mcp-server`.
- Exact interfaces, values, test commands và commit messages: [plan.md](./plan.md).
