# M5.4 Full Workflow MCP Server Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** External agents điều khiển full CreatorFlow workflow qua Streamable HTTP với private-network TLS, project/category permissions, async tasks và external MCP allowlist.

**Architecture:** `CreatorFlow.McpServer` chỉ hosting/auth/MCP tool registration. `CreatorFlow.Core/ExternalMcp` giữ settings, policy, async task orchestration và audit, tái sử dụng AgentRuntime/Delegation/ComfyUI/Timeline/FFmpeg/McpToolGateway hiện có. Windows/Linux hosts start một `McpServerHost` sau Build và shutdown listener trước shared-client cleanup.

**Tech Stack:** .NET 10/C#, ASP.NET Core, ModelContextProtocol + AspNetCore 2.4.1, Microsoft.Extensions.AI 11.0.1, Kestrel HTTPS, xunit v3, Razor/Blazor, local OpenAI-compatible LLM/ComfyUI/FFmpeg.

**Spec:** [spec.md](./spec.md) — design đã được user duyệt 2026-12-11.

## Global Constraints

- Server OFF by default; Streamable HTTP only; no public REST task API, A2A, stdio transport, public Internet, OAuth, resources/prompts/sampling/elicitation/roots.
- `/health` là endpoint duy nhất unauthenticated và chỉ trả `{ "status": "ok", "version": 1 }`; mọi endpoint khác yêu cầu Bearer token 32-byte base64url, rotate invalidates old token ngay.
- Loopback `127.0.0.1:8765`/`[::1]`; private network ON yêu cầu selected-interface HTTPS `:8443`, SAN cert, AllowedHosts và client CIDR allowlist. Reject wildcard/public interface/CIDRs.
- Approved private ranges: RFC1918, `fd00::/8`, `169.254.0.0/16`, `fe80::/10`, `100.64.0.0/10`; loopback được xử lý riêng. `0.0.0.0/0`, `::/0`, wildcard bind và public ranges bị reject.
- Default không có project permission nào → mọi data call trả 403 project_not_allowed. Prerequisites: write=read, agent=read+write+agent, delegation thêm delegation, media=read+write+media, timeline=read+write+timeline, externalMcp=read+externalMcp.
- Tất cả `start_*` là MCP tool results `{ taskId }`; mỗi project một active external task, cross-project concurrent allowed. Global lease bận tạo queued; 409 chỉ khi cùng project còn active.
- Task output/error cap 20,000 chars; prompt 32,000; list 100 entries; audit previews 4,000; request body và `read_workspace_file`/external-agent file reads 64KiB; external MCP call timeout 60s; external schema arrays tối đa 256 items và validation có cancellation.
- External tool cần client ON + `AllowExternalCalls` + project `externalMcp`; read-only cần thêm user-reviewed `TrustedReadOnlyTools`, destructive cần `AllowDestructive`; shell/process/code execution bị chặn tuyệt đối ngay cả khi metadata khẳng định read-only. Generic external writes/WorkspaceTools không được ghi automation/skill/session/delegation/storyboard/task/audit/timeline/workflow control records. Denied audits chỉ ghi workspace-level root khi chưa có authorized `WorkspaceFiles`.
- Child giữ read-only built-ins; delegation max 2/parent message, one active child, 120s timeout, 20k report cap; storyboard vẫn cần user Apply.
- Media chỉ built-in workflow IDs/template parameters; timeline chỉ saved timeline; không raw workflow JSON/provider URLs/FFmpeg args/PID kills/shell.
- Listener stop/rebind chỉ cancel external calls/tasks và close listener; không dispose shared client gateway. App shutdown mới cleanup toàn bộ.
- Startup reconcile persisted queued/running → `canceled` + `CompletedUtc` + `FailureReason=host_restart`, không resume/requeue; reconcile xong trước task mới.
- Evidence không screenshot/secrets; full old+new tests, npm, sequential Windows/Linux builds 0 errors; final review không Critical/Important mở.

## Review Focus

- Public/wildcard bind, CIDR spoof và Host spoof → reject trước khi mở port (T001/T002).
- Token rotation, raw token/TLS key/error leakage → cũ bị từ chối ngay, logs/evidence sạch (T002/T003/T010).
- Project/category confusion và task status/cancel sai category → 403, không có side effect (T001/T003/T005/T006/T007/T008).
- Global lease conflict và cross-project tasks → cùng project 409, khác project song song; không parallel model/canvas mutation (T004/T005).
- Restart khi task active → canceled không resume/backlog; listener stop không dispose shared clients (T005/T002).
- External tool schema validation nhưng destructive/shell bypass → destructive flag vẫn không cho shell/process execution (T008).
- Media/export cancel lúc provider/FFmpeg đang chạy → OS cleanup, không partial output/lease leak (T005/T007).

---

### Task 1: MCP server settings, project permissions và validation

**Files:**
- Create: `CreatorFlow.Core/ExternalMcp/{McpServerSettings,McpProjectPermission,McpServerSettingsValidator,McpServerSettingsStore}.cs`
- Modify: `CreatorFlow.Core/Workspace/AppSettings.cs`
- Test: `CreatorFlow.Test/ExternalMcp/McpServerSettingsTests.cs`

**Interfaces:**
- `McpServerSettings`: `Enabled`, `AllowPrivateNetwork`, `BindAddress`, `Port`, `Token`, `AllowedHosts`, `AllowedClientCidrs`, `EnabledTools`, `Projects`, `TlsCertificatePath`, `TlsCertificatePassword`.
- `McpProjectPermission`: `ProjectName`, `Read`, `Write`, `Agent`, `Delegation`, `Media`, `Timeline`, `ExternalMcp`, `EnabledSkillIds`.
- `McpServerSettingsStore(AppSettings)`: `Get()`, `Save(settings)`, `RotateToken()`, `GetPrincipalHash()`.
- Validator enforce exact ranges/defaults, port 1–65535 (0 chỉ test), selected interface, CIDRs, private-network prerequisites và no raw token logging.

- [ ] **Step 1 — RED:** default OFF/no projects, wildcard/public bind/CIDRs, missing TLS fields, loopback HTTP, private HTTPS, approved RFC1918/ULA/link-local/CGNAT, rotate round-trip và deep-clone settings.
- [ ] **Step 2 — chạy focused tests**, xác nhận FAIL do types/validation chưa tồn tại.
- [ ] **Step 3 — implement models/store/validation**, AppSettings `McpServer` nullable default và legacy null-safe; token generation/rotation timing-safe compare support.
- [ ] **Step 4 — focused GREEN + full suite.**
- [ ] **Step 5 — commit `feat(mcp): add server settings and project permissions`.**

### Task 2: MCP HTTP host, authentication và network lifecycle

**Files:**
- Create: `CreatorFlow.McpServer/{CreatorFlow.McpServer.csproj,McpServerHost.cs,McpAuthMiddleware.cs,McpErrorHandler.cs,McpEndpoint.cs,McpCertificateManager.cs}`
- Modify: `CreatorFlow.App/MauiProgram.cs`, `CreatorFlow.App.Linux/MauiProgram.cs`, `CreatorFlow.slnx`
- Test: `CreatorFlow.Test/ExternalMcp/{McpServerHostTests,McpAuthMiddlewareTests}.cs`

**Interfaces:**
- `McpServerHost.StartAsync(ct) → McpEndpoint` với actual `Url`, `IsPrivateNetwork`, `CertificateFingerprint`; `StopAsync()` idempotent.
- `McpAuthMiddleware` rejects missing/wrong token 401, bad Host/CIDR 403, và gắn `ClientIdHash` + `ClientIp` vào `HttpContext.Items`.
- `McpCertificateManager.EnsureCertificate(settings)` tạo/rotate RSA self-signed cert với SAN đúng selected host, lưu private key local restrictive và trả fingerprint; không ghi key/password vào log.
- `McpErrorHandler` trả sanitized `{ error, reason, details? }` cho 401/403/404/409/422/500.

- [ ] **Step 1 — RED:** OFF no listener, loopback discover requires token, private HTTPS with test cert, wrong Host/CIDR/plain HTTP/wildcard rejected, rotate old token fails, stop idempotent.
- [ ] **Step 2 — implement** Kestrel selected binding, `AddMcpServer().WithHttpTransport(Stateless)` cho bootstrap chưa có tools, `/health`, auth middleware, sanitized errors, host registration after Build và `McpShutdownCoordinator` hook. `ExternalMcpTools` được register từ T003 trở đi.
- [ ] **Step 3 — focused GREEN + real HTTP(S) loopback tests + full suite.**
- [ ] **Step 4 — commit `feat(mcp): add authenticated MCP http host`.**

### Task 3: Read-only MCP tools và error mapping

**Files:**
- Create: `CreatorFlow.McpServer/{ExternalMcpTools.cs,McpToolError.cs}`
- Create: `CreatorFlow.Core/ExternalMcp/{ExternalCallAudit,ExternalCallAuditStore}.cs`
- Test: `CreatorFlow.Test/ExternalMcp/McpReadToolsTests.cs`

**Interfaces:**
- `list_projects` chỉ `Read=true`; `get_canvas_summary`, `read_workspace_file`, `recall`, `get_timeline`.
- `ExternalCallAuditStore(files).SaveAsync(record)`, `ListAsync()` newest first; audit previews cap 4,000 và redacted.
- `McpToolError` maps project_not_allowed/tool_disabled/not_found/validation/conflict/internal without raw exception.

- [ ] **Step 1 — RED:** no allowlist → 403/no project names; read A succeeds/B denied; path escape/reparse rejected; invalid timeline JSON lỗi sanitized; audit có client/project/tool/timing và không secret.
- [ ] **Step 2 — implement** read tools + audit + common policy helpers.
- [ ] **Step 3 — focused GREEN + full suite.**
- [ ] **Step 4 — commit `feat(mcp): expose read only project tools`.**

### Task 4: Write tools và shared mutation lease

**Files:**
- Create: `CreatorFlow.Core/ExternalMcp/ExternalWriteService.cs`
- Modify: `CreatorFlow.McpServer/ExternalMcpTools.cs`, `CreatorFlow.Core/Automations/AutomationManager.cs`
- Test: `CreatorFlow.Test/ExternalMcp/McpWriteToolsTests.cs`

**Interfaces:**
- `create_text_node`, `update_text_node`, `write_workspace_file` require read+write.
- `ExternalWriteService` dùng `AutomationManager.AcquireAgentRunLockAsync` cho mọi mutation, load/save canvas riêng và gọi public `AutomationManager.NotifyCanvasChanged(projectName)` (method mới chỉ phát event, không có side effect khác).
- `write_workspace_file` exclusive by default; overwrite=true chỉ khi được phép.

- [ ] **Step 1 — RED:** create/update chỉ đúng project, exclusive overwrite conflict, path escape không tạo file, UI lease giữ mutation chờ, sau release đúng project + CanvasChanged.
- [ ] **Step 2 — implement** write service + tool methods, không tạo global lock mới nếu đã có.
- [ ] **Step 3 — focused GREEN + full suite.**
- [ ] **Step 4 — commit `feat(mcp): add synchronized project write tools`.**

### Task 5: ExternalTask store, scheduler, cancellation và reconciliation

**Files:**
- Create: `CreatorFlow.Core/ExternalMcp/{ExternalTask,ExternalTaskType,ExternalTaskStatus,ExternalTaskStore,ExternalTaskManager}.cs`
- Test: `CreatorFlow.Test/ExternalMcp/ExternalTaskManagerTests.cs`

**Interfaces:**
- `ExternalTask` fields theo spec; `ExternalTaskStore.SaveAsync/LoadAsync/ListAsync`.
- `ExternalTaskManager.StartAsync(type,projectName,payload,ct) → ExternalTask`, `GetAsync`, `CancelAsync`.
- Một active task/project; cross-project allowed; queued khi lease bận; cancel chỉ task owner; startup reconcile queued/running → canceled host_restart trước start mới.

- [ ] **Step 1 — RED:** same-project 409, cross-project parallel, queued while lease busy, cancel with CompletedUtc, no resume after restart, start only after reconcile.
- [ ] **Step 2 — implement** task state machine/store/scheduler/cancel hooks + shared lease acquisition, error/output caps.
- [ ] **Step 3 — focused GREEN + full suite.**
- [ ] **Step 4 — commit `feat(mcp): add external task lifecycle`.**

### Task 6: Agent và delegation task tools

**Files:**
- Create: `CreatorFlow.Core/ExternalMcp/ExternalAgentService.cs`
- Modify: `CreatorFlow.McpServer/ExternalMcpTools.cs`
- Test: `CreatorFlow.Test/ExternalMcp/ExternalAgentServiceTests.cs`

**Interfaces:**
- `start_agent_task(projectName,task,skillIds?)` dùng `AgentRuntime`, enabled skills allowlist và `AgentTooling.CreateTools` cho built-ins. T008 mới thêm optional filtered external MCP snapshot; T006 không phụ thuộc snapshot chưa tồn tại.
- `start_delegation_task(projectName,purpose,task,repairOf?)` dùng existing `AgentDelegationService` và `DelegationPurpose`; preserve max2/one child/120s/20k.
- Agent/delegation outputs link `SessionId`/`DelegationId`; child không external MCP tools; storyboard remains preview only.

- [ ] **Step 1 — RED:** real fake-chat parent creates exactly one text node, valid storyboard child read-only/no MCP, max2 violation không tạo thêm, cancellation releases lease, invalid skill id denied before model.
- [ ] **Step 2 — implement** agent/delegation tools qua Task 005 task manager; no new delegation path.
- [ ] **Step 3 — focused GREEN + full suite.**
- [ ] **Step 4 — commit `feat(mcp): add agent and delegation tasks`.**

### Task 7: Media generation và timeline/MP4 tools

**Files:**
- Create: `CreatorFlow.Core/ExternalMcp/{ExternalMediaService,ExternalTimelineService}.cs`
- Modify: `CreatorFlow.McpServer/ExternalMcpTools.cs`
- Test: `CreatorFlow.Test/ExternalMcp/{ExternalMediaServiceTests,ExternalTimelineServiceTests}.cs`

**Interfaces:**
- `start_media_generation(projectName,kind,workflowId,prompt,inputAssetPath?)` chỉ built-in `WorkflowTemplates.LoadAsync`, `ComfyUiMediaProvider.SubmitAsync/DownloadAsync`; link `MediaTaskId`.
- `add_timeline_asset`, `set_timeline_audio`, `start_timeline_export` dùng `TimelineEditor.AddAssetAsync` và `FFmpegExportService.ExportAsync`; link `ExportPath`.
- Không raw workflow/provider/FFmpeg args; output errors sanitized.

- [ ] **Step 1 — RED:** workflow id không hợp lệ, provider missing, kind unsupported, media output linked, timeline clip order/audio pad-trim/export path, cancellation không partial output.
- [ ] **Step 2 — implement** media/timeline services qua existing providers và shared mutation lease.
- [ ] **Step 3 — focused GREEN + full suite + real known-good workflow/FFmpeg fixtures nếu có.
- [ ] **Step 4 — commit `feat(mcp): add media and timeline tasks`.**

### Task 8: External MCP allowlist và destructive gate

**Files:**
- Create: `CreatorFlow.Core/ExternalMcp/{ExternalMcpToolPolicy,ExternalMcpToolService}.cs`
- Modify: `CreatorFlow.Core/Mcp/McpServerDefinition.cs`, `CreatorFlow.Core/Mcp/McpToolGateway.cs`
- Test: `CreatorFlow.Test/ExternalMcp/ExternalMcpToolServiceTests.cs`

**Interfaces:**
- `McpServerDefinition` thêm `ExternalAllowedTools`, `TrustedReadOnlyTools` và `DestructiveAllowedTools`; mặc định empty. ExternalAllowed không kế thừa `EnabledTools`; TrustedReadOnly là user-reviewed implementation grant, không suy ra từ server metadata.
- `list_external_mcp_tools` chỉ external allowed; `call_external_mcp_tool` checks server ON + external allowed + project externalMcp + trusted read-only/destructive flag theo classification + timeout 60s.
- `McpExternalExecutionKind { ReadOnly, Destructive, ProcessExecution }`: `ProcessExecution` gồm shell/process/code execution và luôn bị reject; `Destructive` cần `AllowDestructive`. `ReadOnly` cần `TrustedReadOnlyTools`, không cần destructive flag.
- Gateway thêm `CreateExternalSnapshotAsync(files,sessionId,projectPermission,ct)` để agent chỉ nhận external allowed tools.

- [ ] **Step 1 — RED:** client OFF/external OFF/project OFF/destructive OFF/shell classification → 403 và zero outbound calls; schema-valid destructive non-shell chỉ pass khi đủ flags; timeout/redaction.
- [ ] **Step 2 — implement** policy/service/gateway filter + tool metadata validation và audit server/tool identity.
- [ ] **Step 3 — focused GREEN + full suite.**
- [ ] **Step 4 — commit `feat(mcp): add external tool allowlist and destructive gate`.**

### Task 9: `/mcp-server` management UI

**Files:**
- Create: `CreatorFlow.UI/Components/Pages/{McpServer.razor,McpServer.razor.css}`
- Modify: `CreatorFlow.UI/Components/Layout/NavMenu.razor`
- Test: `CreatorFlow.Test/ExternalMcp/McpServerPageRenderingTests.cs`

**Interfaces:**
- UI dùng `McpServerHost`, `McpServerSettingsStore`, `ExternalMcpToolPolicy` và `ExternalCallAuditStore`; không mutate AppSettings trực tiếp ngoài store.
- Network & TLS, token rotate/reveal, project matrix, external allow/destructive, observed listener state và recent calls.

- [ ] **Step 1 — RED:** render default OFF/no projects, enable network validation, add project/category, rotate invalidates old token, secret fields masked, recent calls redacted.
- [ ] **Step 2 — implement** Studio Dark responsive page + navigation + health test/error states.
- [ ] **Step 3 — focused rendering GREEN + full suite + npm + Windows/Linux builds tuần tự.
- [ ] **Step 4 — commit `feat(mcp): add server management ui`.**

### Task 10: Full external-client acceptance

**Files:**
- Create: `specs/011-m5-4-mcp-server/{run-external-acceptance.ps1,evidence/}`

**Interfaces:**
- Script tạo temporary project/settings/test cert, khởi `McpServerHost` thật và official MCP client qua Streamable HTTP/HTTPS. Không print/commit token/TLS private key/secrets.

- [ ] **Step 1 — Network:** loopback wrong/missing token 401, valid discovery/list; private HTTPS allowed CIDR succeeds, wrong CIDR/host/plain HTTP fails.
- [ ] **Step 2 — Project/agent:** no allowlist 403; cấp project rồi read/write + real agent tạo đúng một text node; delegation storyboard valid và child no external tools.
- [ ] **Step 3 — Media/timeline:** real known-good ComfyUI image nếu provider sẵn sàng, add 2 clips, optional audio, export MP4 và ffprobe xác nhận 1080p24/duration/order. Nếu provider unavailable, ghi needs-validation thay vì pass giả.
- [ ] **Step 4 — External MCP:** real test server echo chỉ pass khi đủ flags; denied destructive/shell không outbound call; timeout/redaction.
- [ ] **Step 5 — lưu sanitized `settings.json`, task JSONs, agent/delegation/media/timeline/external-call/audit/export/ffprobe/log artifacts và verification.json; force-add logs; commit `test(mcp): add external workflow evidence`.**

### Task 11: Full verification, security review và convergence

**Files:**
- Modify: `specs/011-m5-4-mcp-server/{tasks.md,checklists/requirements.md}`
- Create: `docs/reviews/2026-12-11-m5-4-ocr-delegate-review.md`

- [ ] **Step 1:** focused suites → full DEFAULT suite → npm → Windows/Linux builds tuần tự; không thread-limit flags; process cleanup.
- [ ] **Step 2:** whole-branch OCR Delegate + focused security review cho token/TLS/CIDR/host, permission confusion, lease/deadlock, startup reconciliation, destructive/external MCP, media/export cancellation và secret handling. Fix Critical/Important bằng regression và scoped re-review.
- [ ] **Step 3:** cập nhật tasks/checklist/final review, commit `docs(mcp): complete server review and convergence`; working tree sạch, chưa merge/push nếu user chưa chọn.

## Self-Review

- **Coverage:** settings/network T001/T002, read/write T003/T004, tasks T005, agent/delegation T006, media/timeline T007, external MCP T008, UI T009, acceptance T010, convergence T011.
- **Type consistency:** mọi `start_*` dùng `ExternalTask` và category từ T001; external gateway chỉ dùng policy mới T008; không tạo REST endpoint mới.
- **Review focus:** public bind/CIDR spoof, token/TLS leak, category confusion, lease conflict, restart, destructive/shell, media/export cancellation đều có owning tests.
- **Proportion:** plan giữ exact interfaces, values, test names và commands; implementation bodies thuộc từng implementer, không phải code transcript.
