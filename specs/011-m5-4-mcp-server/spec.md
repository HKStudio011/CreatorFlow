# Feature Specification: M5.4 — Full Workflow MCP Server

**Feature Branch**: `011-m5-4-mcp-server`

**Created**: 2026-12-11

**Status**: Approved 2026-12-11

**Input**: User chọn full workflow MCP Server, private network có toggle, project allowlist và external allow riêng từng tool.

## Intent & Why

External agents như OpenCode/Hermes cần điều khiển CreatorFlow mà không bắt buộc A2A. Server phải expose đủ workflow cá nhân — project/canvas/files, agent/delegation, media generation và timeline/MP4 export — nhưng mọi quyền đều explicit, auditable và không biến CreatorFlow thành proxy thực thi tùy ý trên private network.

Server là **Streamable HTTP only**: external agents nói chuyện với app đang chạy và dùng chung state/concurrency controls. Stdio server process mới không được dùng vì sẽ tạo thêm state và IPC complexity.

## Goals

- Expose full workflow qua Streamable HTTP với loopback mặc định và private network có toggle.
- Bearer token + HTTPS khi private network ON, client CIDR allowlist và AllowedHosts.
- Project allowlist với per-project permissions cho read, write, agent, delegation, media, timeline và external MCP.
- Async task IDs cho model/delegation/media/export, có status/progress/cancel và resource links.
- External MCP tools chỉ được gọi khi cả client server/tool ON, `AllowExternalCalls` và project `externalMcp` đều được bật.
- Không có arbitrary shell/workflow JSON/FFmpeg arguments/process kill từ external caller.
- Real external-client acceptance cho security, agent, media, timeline và external MCP tools.

## Non-goals / Anti-goals

- Không A2A, MCP stdio transport, remote public Internet, OAuth flow, resources/prompts/sampling/elicitation/roots.
- Không arbitrary shell command, raw ComfyUI workflow JSON, custom FFmpeg args, arbitrary process PID kill hoặc arbitrary provider URLs.
- Không expose tất cả projects/tools mặc định; server, project permissions và external tools mặc đều OFF.
- Không delegated child write tools/MCP tools; child giữ read-only built-ins.
- Không thay đổi M5.1 delegation bounds, M5.2 scheduler/missed-run behavior hoặc M5.3 client/server policy.
- Không cho external caller sửa skill manifests, TLS/token settings, automation definitions hoặc app settings.
- Không auto-apply storyboard, auto-export ngoài task được user cho phép, hoặc long-lived HTTP request chờ media/export xong.

## Approaches đã cân nhắc

### A — Read-only MCP Server

Chỉ list/read project, canvas, workspace và memory. An toàn nhưng không đáp ứng “điều khiển”.

### B — Scoped read+write + agent task

Cho phép sửa canvas/files và chạy parent agent nhưng không delegation/media/export/external MCP. Phạm vi hẹp hơn user đã chọn.

### C — Full workflow MCP Server (user đã chọn)

Bao gồm project/canvas/workspace read+write, agent/delegation, media generation, timeline/MP4 export và external MCP tools. Các stage được acceptance riêng nhưng feature chỉ hoàn tất khi đủ toàn bộ scope.

## User Decisions

- **Full workflow:** agent/delegation, media generation, timeline/MP4 export và external MCP tools.
- **Private network có toggle:** mặc định loopback; private network ON yêu cầu HTTPS, selected bind address, client CIDR allowlist và AllowedHosts.
- **Project allowlist:** mặc định không project nào được expose; user cấp project và nhóm quyền riêng.
- **External allow per tool:** client server/tool ON + `AllowExternalCalls` + project `externalMcp` đều bắt buộc; destructive tools cần thêm `AllowDestructive`.
- **External arguments:** chỉ validate theo tool schema; shell/process/code-execution tools bị chặn tuyệt đối trong M5.4.
- **Private-network enforcement:** reject wildcard/public interface và CIDR ngoài approved private ranges.
- **Async tasks:** `start_* → taskId → get_task_status → cancel_task`, không giữ request chờ kết quả lâu.

## Architecture

### Process và hosting

- Thêm `CreatorFlow.McpServer` project cho ASP.NET hosting và official `ModelContextProtocol.AspNetCore` **2.4.1**. Core giữ net10 thuần, không MAUI/ASP.NET references.
- `CreatorFlow.McpServer` reference Core; Windows/Linux hosts reference server project và start một `McpServerHost` singleton sau `MauiApp.Build()`. Server không reference UI.
- `McpServerHost` dùng chung `AppSettings`, `ProjectStore`, `IChatClient`, `AutomationManager`, `McpToolGateway` và `McpShutdownCoordinator`; host shutdown dừng listener trước MCP client process cleanup.
- HTTP pipeline có request-size cap **64 KiB**, sanitized error responses, no raw exception messages, health endpoint `/health` không chứa secret/tool metadata.
- `/mcp` endpoint và task/tool APIs đều yêu cầu Bearer token; `/health` là endpoint duy nhất không yêu cầu auth và chỉ trả `{ "status": "ok", "version": 1 }`.

### Network và authentication

- Mặc định `Enabled=false`, `AllowPrivateNetwork=false`, `BindAddress=127.0.0.1`, `Port=8765`.
- Loopback cho phép `http://127.0.0.1:8765` và `[::1]`; không bind các interface khác.
- `AllowPrivateNetwork=true` bắt buộc:
  - `https://<selected-interface>:8443`, chỉ một địa chỉ interface do user chọn; không wildcard `0.0.0.0`/`::`.
  - TLS certificate có SAN đúng selected host/IP; private key chỉ lưu local với restrictive permissions và không vào evidence/log.
  - `AllowedHosts` chỉ chứa hostname/IP user cấu hình; request Host khác bị reject để chống DNS rebinding.
  - `AllowedClientCidrs` là danh sách CIDRs được user cấp; request từ địa chỉ ngoài danh sách bị reject.
  - **Code-level enforcement:** wildcard `0.0.0.0/0`, `::/0` và public interface/CIDRs bị reject. Chỉ loopback, RFC1918 (`10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`), IPv6 ULA `fd00::/8`, link-local `169.254.0.0/16`, `fe80::/10` và CGNAT `100.64.0.0/10` được chấp nhận. Client vẫn phải khớp `AllowedClientCidrs`.
- Bearer token là 32-byte random base64url, lưu `mcpServer.token` trong app settings. Mọi caller phải gửi `Authorization: Bearer <token>`; token ID/audit chỉ lưu SHA-256 prefix, không lưu raw token.
- Rotate token làm invalidate token cũ ngay lập tức, không giữ danh sách tokens hợp lệ dài hạn. UI chỉ hiển thị token khi user chọn reveal; token/certificate/private key không xuất hiện trong logs/evidence.

### Authorization model

`McpServerSettings` có `Enabled`, network fields, `Token`, `EnabledTools`, `Projects[]`.

Mỗi `McpProjectPermission` có `ProjectName`, `Read`, `Write`, `Agent`, `Delegation`, `Media`, `Timeline`, `ExternalMcp`, và `EnabledSkillIds[]`.

- Không có `Projects[]` entry nào → chỉ `/health` khả dụng; mọi project/data tool bị **403 project_not_allowed**.
- `list_projects` chỉ trả các project có `Read=true`; project khác không bị lộ tên.
- Mọi tool call đều kiểm tra `server.Enabled`, tool enabled globally, project entry và category permission. Tool mới mặc định disabled.
- `EnabledSkillIds` chỉ cho phép những skill đã tồn tại và được user chọn cho external agent run; không cho external caller sửa danh sách này.

Prerequisites: `write` yêu cầu `read`; `agent` yêu cầu `read+write+agent`; `delegation` yêu cầu thêm `delegation`; `media` yêu cầu `read+write+media`; `timeline` yêu cầu `read+write+timeline`; `externalMcp` yêu cầu `read+externalMcp`. `get_task_status` và `cancel_task` yêu cầu `read` cộng category của task tương ứng, không chỉ `agent`.

### Task model

`ExternalTask` lưu tại project `externalTasks/<id>.json`:

- `Id`, `ProjectName`, `Type=agent|delegation|media|timelineExport`, `Status=queued|running|done|error|canceled`.
- `CreatedUtc`, `StartedUtc`, `CompletedUtc`, `Progress`, `Output`/`Error` cap **20,000 ký tự**.
- `SessionId`, `DelegationId`, `MediaTaskId`, `ExportPath` nullable tùy task type.
- `ClientIdHash`, `ClientIp`, `CancellationRequested` và `FailureReason` đã redact.

Tất cả đều là **MCP tools**, không có public REST task API. `start_*` trả structured `{ taskId }` qua MCP `tools/call`, không phải HTTP 202 riêng.

Mỗi project chỉ có **một active external task**, nhưng các projects khác nhau có thể queued/running song song. `start_*` khi global lease bận tạo `queued` chờ lease; chỉ trả **409 task_active** khi cùng project đã có queued/running external task. Read-only calls không bị chặn.

Agent/delegation giữ global agent-run lease suốt run. External MCP calls cũng chiếm lease vì có thể mutate. Media/export chỉ giữ lease khi load/mutate/save project state; long-running provider/FFmpeg work không giữ lease suốt toàn bộ task. Mọi task và external mutation phải tuân thủ cùng lease semantics với interactive/automation model/canvas mutations.

Mọi client dùng cùng bearer token là **cùng một principal**. Status/cancel chỉ kiểm tra project/category permission, không phụ thuộc IP hay token rotation. `ClientIdHash=SHA256(token)` chỉ để audit, không phải authorization identity.

`cancel_task` chỉ hủy task do caller sở hữu: request cancellation, dùng OS-owned Job/process-group cleanup của M5.3/F01, rồi ghi `canceled` với `CompletedUtc`. Không expose PID và không kill process ngoài task ownership.

### Tool surface

| Category | Tools |
|---|---|
| `read` | `list_projects`, `get_canvas_summary`, `read_workspace_file`, `recall`, `get_timeline` |
| `write` | `create_text_node`, `update_text_node`, `write_workspace_file` |
| `agent` | `start_agent_task`, `get_task_status`, `cancel_task` |
| `delegation` | `start_delegation_task` với `purpose=general|storyboard`, cùng `get_task_status`/`cancel_task` |
| `media` | `start_media_generation` với `kind=image|video`, built-in `workflowId`, prompt, optional existing input asset |
| `timeline` | `add_timeline_asset`, `set_timeline_audio`, `start_timeline_export` |
| `externalMcp` | `list_external_mcp_tools`, `call_external_mcp_tool` |

Ràng buộc:

- `start_delegation_task` dùng `AgentDelegationService` hiện hữu: max 2 delegations/parent message, một active child, 120s timeout, 20k report cap; child chỉ read-only built-ins và không external MCP tools.
- `start_media_generation` chỉ nhận built-in `workflowId` và parameters được template cho phép; không raw JSON, không đổi provider URL. Input asset phải qua workspace guards.
- `start_timeline_export` dùng timeline đã lưu và optional audio đã set; không nhận FFmpeg args. Export ghi `exports/<timestamp>.mp4` và trả `ExportPath`.
- `call_external_mcp_tool` yêu cầu client server/tool ON + tool `AllowExternalCalls` + project `externalMcp`; call timeout tối đa **60 giây** và audit tên server/tool. Read-only tools còn yêu cầu per-tool `TrustedReadOnlyTools` do user xác nhận sau khi review implementation; `ReadOnlyHint`, name và description của server không phải là bằng chứng an toàn.
- External arguments chỉ validate theo tool schema, không rewrite. Tool có write/delete/execute side effects cần thêm per-tool `AllowDestructive` (mặc định OFF). **Shell/process/code-execution tools bị chặn tuyệt đối** trong M5.4, kể cả khi `AllowDestructive=true` hoặc metadata khẳng định read-only. UI phải cảnh báo destructive tools có thể thay đổi/xóa dữ liệu ngoài CreatorFlow.
- `write_workspace_file` mặc định exclusive, `overwrite=false` trừ khi project `Write` được bật và caller truyền `overwrite=true` tường minh. Mọi path đi qua workspace guards/no-reparse checks. Root `canvas.json` chỉ ghi qua validated canvas mutation. Cấm ghi automation/skill/session/delegation/storyboard/task/audit/timeline/workflow control records bằng generic external write hoặc external-agent `WorkspaceTools`; chỉ dedicated tools được thay đổi các records đó.
- Direct agent prompts tối đa **32,000 ký tự**; danh sách tools/results tối đa **100 entries**; tool result previews/audit tối đa **4,000 ký tự**. `read_workspace_file` và external-agent file reads giới hạn **64 KiB**, reject trước khi buffer oversized content. External schema arrays giới hạn **256 items** và validation có cancellation.

### Listener restart, app crash và startup reconciliation

- Tắt server hoặc rebind chỉ cancel external calls/tasks và đóng listener. Không dispose shared MCP client gateway/processes mà interactive UI/Automation đang dùng. App shutdown mới cleanup toàn bộ shared gateway.
- Persisted `queued/running` khi listener/app restart hoặc crash chuyển `canceled` với `CompletedUtc` và `FailureReason=host_restart`. Không resume/requeue và không tạo thêm missed run trùng.
- Reconciliation phải hoàn tất trước khi nhận task mới; sau đó mới cho phép `start_*`.

### Audit và errors

- Mỗi call ghi `mcpServerCalls/<id>.json`: `Id`, `ClientIdHash`, `ClientIp`, `ProjectName`, `Tool`, `TaskId`, `Status`, timestamps, redacted `ArgumentsPreview`, `ResultPreview`, `Error`. Chỉ calls đã authorize project mới được ghi vào project store. Denied calls hoặc calls chưa có authorized `WorkspaceFiles` ghi vào workspace-level audit root; không mở project bị từ chối, không tạo project-existence oracle và không thay denial gốc bằng lỗi audit của project đó.
- Preview cap **4,000 ký tự**; dùng cùng redaction cho configured secrets, common secret keys và nested/escaped JSON.
- Error JSON `{ error, reason, details? }` với `401 unauthorized`, `403 forbidden`, `404 not_found`, `409 conflict`, `422 validation_error`, `500 internal_error`; không raw exception, stack trace, command, header/env values hay token.

### UI `/mcp-server`

- Dùng Studio Dark hiện có: charcoal `#14161A`, panel `#1D2026`, border `#2A2E37`, text `#E6E8EC`, muted `#8B93A3`, teal `#3FC7B2`, amber `#E8A33D`, error `#F08A7E`; system-ui/Segoe UI, headings 24px/body 13px, responsive hai cột → một cột.
- Header có server switch và observed listener state, không chỉ configured Enabled.
- Sections: Network & TLS, Token, Project permissions, External MCP allowlist, Recent calls.
- Network section có private-network toggle, bind interface, port, CIDRs, AllowedHosts, certificate generate/rotate/fingerprint và test health.
- Project permission matrix hiển thị rõ `project → Read/Write/Agent/Delegation/Media/Timeline/ExternalMcp/Skills`; mọi switch OFF mặc định và không có project nào được thêm tự động.
- Copy sentence case: “Bật MCP server”, “Cho phép mạng nội bộ”, “Thêm project”, “Cho phép gọi từ bên ngoài”, “Đang lắng nghe”, “Chưa cấp quyền project nào”.

## Functional Requirements

- **FR-001**: System MUST provide Streamable HTTP MCP hosting with server OFF by default, loopback defaults and explicit host start/stop lifecycle.
- **FR-002**: System MUST require Bearer token on every MCP/tool/task endpoint except minimal `/health`, support rotation and never log raw token/TLS key.
- **FR-003**: Private network ON MUST require selected-interface HTTPS, TLS SAN, AllowedHosts and client CIDR allowlist; no wildcard binding or plain HTTP.
- **FR-004**: System MUST deny all project access by default and enforce global + per-project + per-category permissions for every call.
- **FR-005**: System MUST implement the tool surface in the table without arbitrary shell/workflow/FFmpeg/provider/process arguments.
- **FR-006**: Async tasks MUST persist project/status/progress/output/error/client/timestamps and support get/cancel with one active external task per project.
- **FR-007**: Agent/delegation MUST reuse existing runtime/lock/bounds; child remains read-only and cannot use external MCP tools.
- **FR-008**: Media/export MUST use configured providers and saved timeline only, with real artifact paths and no arbitrary provider/FFmpeg configuration.
- **FR-009**: External MCP calls MUST enforce client ON + AllowExternalCalls + project externalMcp and record server/tool identity.
- **FR-010**: System MUST redact and cap all audit/error previews and never expose raw exceptions/secrets.
- **FR-011**: `/mcp-server` MUST manage network/token/project permissions/external allowlists and show observed listener/audit state.
- **FR-012**: System MUST provide real external-client acceptance for loopback/private network, forbidden access, agent, delegation, media/export and external MCP calls.
- **FR-013**: Full old+new tests MUST pass; npm and sequential Windows/Linux builds MUST have 0 errors; final security review MUST have no Critical/Important open.

## User Scenarios & Testing

### US1 — Private network và authorization (P1)

1. Server OFF → no listener. Enable loopback → real client discovers tools chỉ sau Bearer token; sai token nhận 401.
2. Private network OFF → non-loopback bind bị chặn. ON thiếu TLS/CIDR/host → validation fail trước khi mở port.
3. Private network ON với test certificate → HTTPS client được CIDR cho phép gọi thành công; CIDR/IP khác và Host sai bị từ chối; plain HTTP không được mở.
4. Không có project allowlist → mọi data call trả 403 project_not_allowed và không lộ project names.
5. Rotate token → token cũ bị từ chối ngay, token mới pass; logs không chứa raw token.

### US2 — Project/canvas/workspace (P1)

1. Cấp `read` cho project A → chỉ project A được list/read; project B không xuất hiện.
2. Cấp `write` cho A → create/update text node và write exclusive file thành công, audit có project/client/tool/status. Bị deny ở B và khi `Write=false`.
3. Gọi `overwrite=true` khi chưa được phép → 403; path escape/reparse bị chặn và không ghi file ngoài workspace.
4. UI/Automation đang giữ lease → external mutation chờ, không chạy song song; lease release → mutation chạy đúng project và UI thấy `CanvasChanged`.

### US3 — Agent và delegation (P1)

1. `start_agent_task` trả 202/taskId; task queued/running rồi done với real model tạo đúng một text node. `get_task_status` có session/output/status.
2. Start task thứ hai khi task đầu active → 409, không tạo task/run thứ hai.
3. `start_delegation_task(purpose=storyboard)` tạo valid storyboard draft; child chỉ read-only built-ins, không external MCP tools; preview vẫn cần user Apply.
4. Cancel active task → canceled + CompletedUtc, process tree exit, không resume/backlog; run error đã redact và lease được release.

### US4 — Media và timeline (P2)

1. `start_media_generation(kind=image, workflowId=<known-good>)` tạo task/mediaTask liên kết và output image asset thật khi provider sẵn sàng; không raw workflow JSON.
2. Thêm image/video assets vào timeline, optional audio; `start_timeline_export` tạo MP4 đúng thứ tự, 1080p24 H.264 và audio pad/trim nếu có.
3. `get_task_status` cho media/export có progress và `ExportPath`; `ffprobe` xác nhận media/duration, không partial output khi cancel/error.
4. Media/export bị từ chối khi project không có category tương ứng hoặc provider chưa cấu hình.

### US5 — External MCP tools (P2)

1. Server/tool ON + AllowExternalCalls + project externalMcp → `list_external_mcp_tools` chỉ thấy tool được phép và `call_external_mcp_tool` trả kết quả thật.
2. Thiếu bất kỳ điều kiện nào → 403 và không có outbound call; tool mới không tự xuất hiện trong allowlist.
3. External call quá 60 giây → timeout/cancel có audit và không process/connection treo.
4. Tool error chứa dummy secret → error/audit/UI đều redact, không raw inner exception.

### US6 — UI và operations (P2)

1. User bật server/network/project permissions ở `/mcp-server`, rotate token/certificate và thấy observed listener state thay đổi đúng.
2. Tắt server hoặc private network → listener đóng và existing calls bị cancel theo lifecycle; client process cleanup hoàn tất.
3. Recent calls hiển thị client IP/tool/project/status/errors đã redact; secret fields không bao giờ render raw values.

## Success Criteria

- **SC-001**: Cả loopback và private-network HTTPS có real external-client round-trip; invalid token/host/CIDR đều bị chặn trước khi có data access.
- **SC-002**: Không có project allowlist → 100% data calls bị từ chối; mọi enabled category chỉ hoạt động đúng project được cấp.
- **SC-003**: Real agent/delegation tạo đúng artifacts; one active external task per project và cancel không orphan process/backlog.
- **SC-004**: Real media asset và MP4 được tạo/verified; external MCP call chỉ chạy khi đủ cả ba permissions.
- **SC-005**: Full old+new suite, npm và Windows/Linux builds 0 errors; no-MCP behavior nguyên trạng.
- **SC-006**: OCR Delegate/security review không còn Critical/Important; evidence không chứa raw token/TLS key/secrets và không cần screenshots.

## Assumptions & Constraints

- Private network là LAN/VPN do user kiểm soát, không phải public Internet. User chịu trách nhiệm trust certificate phía client.
- Local OpenAI-compatible LLM và ComfyUI chỉ được dùng khi đã cấu hình; thiếu provider thì task error rõ, không fake thành công.
- Media/export acceptance dùng real provider khi sẵn sàng; nếu không sẵn sàng phải ghi needs-validation thay vì đánh dấu full workflow hoàn tất.
- Không tạo worktree mới; code identifiers English + XML docs; docs/UI Vietnamese; Core không reference ASP.NET.

## Builder Check Resolutions

- `start_*` là MCP tool results, không phải REST 202/API surface.
- Permission prerequisites được quy định tường minh; status/cancel theo task category.
- Bearer-token clients là cùng principal; `ClientIdHash` chỉ để audit.
- Global lease bận tạo `queued`; 409 chỉ khi cùng project còn active external task.
- Listener stop/rebind không dispose shared MCP clients; app shutdown mới cleanup toàn bộ.
- Restart/crash reconcile persisted tasks thành `canceled`, không resume/requeue.
- External destructive tools cần `AllowDestructive`; shell/process/code execution vẫn bị chặn tuyệt đối.
- Private-network ranges được enforce trong code; wildcard/public interface và CIDR ngoài approved ranges bị reject.
