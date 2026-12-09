# Feature Specification: M5.3 — MCP Client

**Feature Branch**: `010-m5-3-mcp-client`

**Created**: 2026-12-07

**Status**: Approved 2026-12-07

**Builder check**: 2026-12-07 — `nothing important left`

**Input**: User chọn roadmap B: M5.3 MCP Client → M5.4 MCP Server → M5.5 A2A. M5.3 phải test thật cả stdio và HTTP; có bật/tắt từng server và từng tool toàn app; Automation dùng MCP tools qua skill allowlist.

## Intent & Why

CreatorFlow cần sử dụng capabilities từ MCP servers bên ngoài mà không hard-code từng integration. User có thể cấu hình server một lần cho toàn app, chủ động cấp quyền ở cả mức server và tool, rồi dùng các tool đó trong interactive parent agent hoặc trong Automation có skill allowlist tường minh.

M5.3 chỉ là MCP Client. MCP Server để external agents điều khiển CreatorFlow và A2A là các feature sau, không bị trộn vào acceptance của feature này.

## Goals

- Kết nối MCP servers qua cả **stdio** và **Streamable HTTP** bằng cùng một configuration/policy model.
- Discover MCP tools và đưa chúng vào agent tool pipeline mà không thay đổi behavior khi chưa cấu hình MCP.
- Có master switch cho từng server và allowlist riêng cho từng tool, áp dụng toàn app.
- Interactive parent agent dùng mọi tool đang được phép; Automation chỉ dùng intersection của global policy và skill allowlist.
- Audit lifecycle/tool calls, bounded errors/output, cancellation và cleanup process/connection.
- Có integration tests và real-model acceptance trên **cả hai transports**, không dùng mock client làm bằng chứng chính.

## Non-goals / Anti-goals

- Không MCP Server, A2A, legacy HTTP+SSE, MCP resources/prompts, OAuth flow hoặc remote server registry/marketplace.
- Không cho delegated child agents dùng MCP tools; read-only contract của M5.1 giữ nguyên.
- Không override theo project/session: cấu hình và quyền MCP là toàn app.
- Không tự bật server/tool, tự phê duyệt tool mới hoặc cho skill vượt global policy.
- Không chạy shell command do remote server trả về; stdio command chỉ do user cấu hình.
- Không hứa sandbox cho stdio executable: nó chạy với quyền của user và UI phải cảnh báo rõ trust boundary này.
- Không ghi secrets thô vào audit, session evidence, build log hoặc test artifacts.
- Không thay đổi M5.2 scheduling/delegation semantics hoặc mở parallel agent runs.

## Approaches đã cân nhắc

### A — Một feature làm MCP Client + MCP Server + A2A

Bị loại vì acceptance và security review quá lớn; MCP Client hoàn thành vẫn bị chặn bởi hai giao thức còn lại.

### B — Ba feature liên tiếp, bắt đầu bằng MCP Client (user đã chọn)

M5.3 xây dynamic tool discovery, global policy và audit. M5.4 tái sử dụng ranh giới application/policy cho external agents; M5.5 giữ A2A ở agent task/message/artifact level. Mỗi feature có spec, TDD, evidence và convergence riêng.

### C — MCP Server trước

Bị loại sau khi user chọn B. Mở CreatorFlow cho external agents trước khi có policy/audit nền sẽ tăng bề mặt bảo mật và làm MCP Client phải thích nghi với quyết định server sớm.

## User Decisions

- Hỗ trợ và kiểm thử **cả stdio và HTTP**, không chọn một transport đại diện.
- Có **cả server ON/OFF và từng tool ON/OFF**.
- Cấu hình/quyền áp dụng **toàn app**, không theo project.
- Interactive parent được dùng enabled MCP tools.
- Automation được dùng MCP tool chỉ khi server ON, tool ON và tool có trong `tools[]` của skill.
- Delegated child agents không được dùng MCP tools trong M5.3.

## Design Decisions

### Configuration và policy

- `AppSettings` giữ danh sách `McpServers`; file settings hiện hữu vẫn là nguồn cấu hình toàn app. Không có project selector trên trang MCP.
- Mỗi server có: `id`, `name`, `enabled`, `transport`, `enabledTools`, timeout configuration và đúng một nhóm field transport:
  - `stdio`: `command`, `args[]`, optional `workingDirectory`, `environment{}`.
  - `streamableHttp`: `url`, `headers{}`.
- Server id dùng `a-z`, `0-9`, `-`, tối đa 32 ký tự và duy nhất theo `Ordinal`. Tên hiển thị không rỗng.
- `enabledTools` lưu exposed tool ids được user bật. Tool mới xuất hiện mặc định **OFF**. Preferences của tool tạm biến mất được giữ lại; nếu tool cùng identity xuất hiện lại thì trạng thái trước đó được khôi phục.
- Exposed id có dạng `mcp__<serverId>__<originalToolName>`. Chỉ chấp nhận original name phù hợp tool-calling name rules của runtime và tổng exposed id tối đa 128 ký tự. Không silently slugify/rename vì có thể tạo collision hoặc gọi nhầm tool. Duplicate/invalid names làm discovery của server đó thất bại với lỗi xác định.
- `mcp__` là namespace dành riêng; MCP tools không được đè built-in tools hoặc tool từ server khác.
- Server OFF loại toàn bộ tools khỏi mọi run nhưng giữ `enabledTools`. Tool OFF bị loại độc lập. Effective permission = server enabled + tool enabled + discovered identity hợp lệ.
- Giới hạn builder-proposed: tối đa 16 servers, 128 discovered tools/server và 256 enabled MCP tools toàn app để giữ tool list của model có giới hạn.

### Runtime và thay đổi quyền

- Một singleton connection/policy manager được đăng ký ở cả hai hosts; nó quản lý connect/reconnect/dispose và tạo immutable tool snapshot cho mỗi agent run.
- Run mới chỉ nhận tool snapshot từ cấu hình tại thời điểm bắt đầu. Tool/server được bật mới không xuất hiện giữa run.
- **Disable/delete là permission narrowing và có hiệu lực ngay ở invocation boundary:** mỗi MCP wrapper kiểm tra policy hiện tại trước khi gọi remote tool. Vì vậy tắt server/tool trong lúc run vẫn chặn invocation tiếp theo dù tool còn trong snapshot.
- Một run đang giữ global agent-run lease vẫn là run duy nhất; discovery/test connection không được tạo thêm agent run hoặc thay đổi scheduler.
- Nếu enabled MCP tools không khả dụng ở interactive run, UI báo rõ server/tools bị loại và cho phép user tiếp tục với built-in tools; không im lặng giảm capability. Nếu skill của Automation yêu cầu MCP tool đang tắt, deleted hoặc unavailable, run chuyển `error` trước khi gọi model.
- `delegate_task` và read-only child tool set giữ nguyên. Không truyền MCP tools vào `AgentDelegationService`.

### Transport lifecycle

- Dùng official MCP C# SDK và pin version trong technical plan sau compatibility check; không tự viết JSON-RPC transport.
- `ModelContextProtocol.Core` là dependency client phía Core. ASP.NET hosting chỉ được xuất hiện ở test server/tooling cho HTTP acceptance, không trong Core/UI production dependency graph.
- stdio khởi chạy executable trực tiếp bằng executable + argument list, không qua shell. Manager chỉ sở hữu process do nó khởi chạy và phải dispose/kill process tree có giới hạn khi reconnect/delete/app shutdown.
- stdio không kế thừa toàn bộ environment của parent: dùng curated default variables của SDK rồi overlay configured values để tránh rò parent credentials vào third-party child process.
- stdio stderr và connection health logs phải bounded; protocol stdout không được ghi thành text log vô hạn.
- Streamable HTTP phải chọn explicit `HttpTransportMode.StreamableHttp`, không dùng `AutoDetect` vì có thể fallback xuống legacy SSE. Chấp nhận `https://`; `http://` chỉ được phép cho loopback (`localhost`, `127.0.0.1`, `::1`). Custom headers hỗ trợ bearer/API key do user cấu hình; OAuth browser flow không thuộc M5.3.
- Connect timeout mặc định 15 giây (cho phép 1–300 giây), tool-call timeout mặc định 60 giây (cho phép 1–3600 giây); agent cancellation luôn được truyền xuống transport. Giá trị có thể điều chỉnh trong plan nếu SDK có contract tốt hơn nhưng phải bounded.
- Delete/disable server dừng connection/process tương ứng. App shutdown dispose toàn bộ clients và stdio children; không còn process do app sở hữu sau khi host đóng.

### Tool results và audit

- Text results được trả về model. Các content types khác chỉ được pass-through khi SDK/`Microsoft.Extensions.AI` biểu diễn được an toàn; loại không hỗ trợ phải báo lỗi tường minh, không silently stringify hoặc bỏ mất.
- Tool output đưa vào model và audit phải có size budget. Builder đề xuất cap text result 64 KiB và audit preview 4 KiB; oversized result được cắt có marker hoặc reject nhất quán, không tạo chuỗi copy lũy tiến vô hạn.
- Mỗi call ghi audit trong project đang thực thi tại `mcpCalls/<id>.json`: server/tool ids, session id, optional automation run id, status, started/completed/duration, redacted argument/result previews và error category/message đã redact.
- Redaction che configured header/environment values và các key secret phổ biến (`authorization`, `apiKey`, `token`, `secret`, `password`). Audit không lưu command environment toàn bộ hoặc HTTP headers toàn bộ.
- Unit tests dùng dummy secrets; committed evidence phải qua secret scan. MCP call audit bổ sung cho session/run records, không thay thế chúng.

### Skills và Automation

- Skill manifest chấp nhận thêm exposed MCP ids ngoài built-in `KnownToolList`; built-in validation cũ không đổi.
- Interactive parent không cần liệt kê MCP ids trong skill: mọi globally enabled MCP tools đều khả dụng, còn built-ins tiếp tục theo enabled skills như M5.2.
- Automation resolve built-ins theo skill và MCP tools theo intersection `skill.tools ∩ globallyEnabledTools`. Bất kỳ MCP id nào trong skill không resolve được đều là lỗi fail-closed trước model call.
- Run record `excludedTools` ghi MCP ids bị policy loại khi cần audit; không tự fallback sang tool khác. `defaultTask`, scheduler, queued/missed/shutdown behavior giữ nguyên.

### UI direction — `/mcp`

- Thêm một trang MCP riêng trong navigation thay vì nhồi connection lifecycle và tool matrix vào Settings. Trang không có project selector và dùng cùng Studio Dark design system.
- **Palette:** dùng lại charcoal `#14161A`, panel `#1D2026`, border `#2A2E37`, text `#E6E8EC`, muted `#8B93A3`, teal `#3FC7B2`; amber `#E8A33D` chỉ cho warning/pending và `#F08A7E` cho error. Không thêm gradient hoặc decorative hero.
- **Typography/layout:** giữ `system-ui`/Segoe UI hiện có, tiêu đề 24px và body 13px. Hai cột desktop: server list 300–340px bên trái, connection + tools + audit bên phải; một cột ở viewport hẹp. Nội dung left-aligned, controls có label và keyboard focus rõ.
- **Điểm nhận diện duy nhất:** một “permission rail” thể hiện trực tiếp `Server → Tool → Agent`; phần còn lại tối giản, không motion trang trí. Disable server làm rail/tools mờ nhưng vẫn đọc được saved preferences.
- Copy bằng tiếng Việt sentence case, nêu hành động cụ thể: “Thêm server”, “Kiểm tra kết nối”, “Làm mới tools”, “Lưu cấu hình”. Empty state hướng dẫn thêm stdio hoặc HTTP server; lỗi nêu nguyên nhân và cách kiểm tra.

```text
MCP servers                                      [Thêm server]
┌──────────────────┐  ┌────────────────────────────────────────┐
│ ● Local tools    │  │ Local tools                 Server [ON] │
│ ○ Remote HTTP    │  │ stdio | Streamable HTTP                 │
│                  │  │ Command / URL và fields tương ứng       │
│                  │  │ [Lưu] [Kiểm tra kết nối] [Xóa]          │
│                  │  ├────────────────────────────────────────┤
│                  │  │ Tools                    [Làm mới]      │
│                  │  │ [x] mcp__local__echo                    │
│                  │  │ [ ] mcp__local__new_tool       Mới      │
│                  │  ├────────────────────────────────────────┤
│                  │  │ Recent calls / trạng thái / lỗi đã redact│
└──────────────────┘  └────────────────────────────────────────┘
```

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Cấu hình và discover trên cả hai transports (Priority: P1)

User thêm stdio server hoặc Streamable HTTP server, kiểm tra kết nối và xem danh sách tools thật.

**Why this priority**: Không có connection/discovery thì mọi policy và agent integration đều vô nghĩa.

**Independent Test**: Chạy cùng deterministic MCP test server ở hai modes; cả hai đều initialize, list tools và dispose thành công.

**Acceptance Scenarios**:

1. **Given** stdio config hợp lệ, **When** user kiểm tra kết nối, **Then** app khởi chạy process, discover cùng tool contract và dọn process khi dispose.
2. **Given** loopback Streamable HTTP config hợp lệ, **When** kiểm tra kết nối, **Then** app discover đúng cùng tool contract mà không cần stdio process.
3. **Given** URL remote không HTTPS, command rỗng hoặc duplicate id, **When** lưu, **Then** validation chặn cấu hình trước khi tạo connection.
4. **Given** server trả duplicate/invalid tool names, **When** discovery, **Then** lỗi xác định server/tool và không expose một tool nhầm identity nào.

---

### User Story 2 - Bật/tắt server và từng tool toàn app (Priority: P1)

User bật server, chọn tools được phép và thấy cùng policy được áp dụng ở mọi project.

**Why this priority**: Đây là trust boundary chính của MCP Client.

**Independent Test**: Thay đổi hai mức toggles rồi kiểm tra effective tool snapshots và invocation guard mà không cần model.

**Acceptance Scenarios**:

1. **Given** server OFF và tool ON đã lưu, **When** tạo interactive/automation snapshot, **Then** không có MCP tool nào khả dụng.
2. **Given** server ON, **When** chỉ một tool ON, **Then** đúng tool đó xuất hiện; tool mới mặc định OFF.
3. **Given** run đang có tool snapshot, **When** user tắt tool/server, **Then** invocation tiếp theo bị chặn và có audit, dù snapshot chưa thay đổi.
4. **Given** user tắt rồi bật lại server, **When** discovery hoàn tất, **Then** tool preferences trước đó được khôi phục.

---

### User Story 3 - Interactive parent gọi MCP tool (Priority: P1)

User yêu cầu parent agent thực hiện một việc cần MCP tool đang bật và nhận được kết quả cùng audit.

**Why this priority**: Đây là giá trị trực tiếp của MCP Client.

**Independent Test**: Với deterministic `echo`/structured tool, agent runtime phải gọi đúng exposed id và trả kết quả trên từng transport.

**Acceptance Scenarios**:

1. **Given** `echo` ON, **When** local model được yêu cầu gọi nó qua stdio, **Then** session và MCP call audit chứng minh đúng request/response.
2. **Given** cùng tool qua HTTP, **When** chạy cùng acceptance prompt, **Then** kết quả tương đương và không có transport-specific behavior.
3. **Given** tool OFF hoặc server disconnected, **When** agent cố gọi exposed id, **Then** invocation bị chặn/error rõ và không có fallback tool.
4. **Given** delegated child được tạo, **When** inspect child tools, **Then** không có MCP tool nào và read-only contract không đổi.

---

### User Story 4 - Automation dùng skill-scoped MCP tools (Priority: P2)

User tạo skill có MCP tool id và Automation chỉ được dùng tool đó trong global allowlist.

**Why this priority**: Background execution cần quyền hẹp hơn interactive parent.

**Independent Test**: Chạy Automation với fake deterministic chat client + real MCP test server, không cần UI.

**Acceptance Scenarios**:

1. **Given** skill chứa `echo` và global `echo` ON, **When** automation chạy, **Then** chỉ MCP tool đó được thêm vào skill tools.
2. **Given** skill chứa `echo` nhưng global tool/server OFF, **When** automation bắt đầu, **Then** run `error` trước model call và ghi exclusion/lý do.
3. **Given** skill không chứa MCP id nhưng global có nhiều tools ON, **When** automation chạy, **Then** không MCP tool nào được thêm.
4. **Given** skill chứa tool đã bị xóa khỏi server, **When** automation bắt đầu, **Then** run báo unavailable identity thay vì gọi tool thay thế.

---

### User Story 5 - Lifecycle, failure và audit (Priority: P2)

User thấy trạng thái lỗi dễ hiểu; app không giữ process/connection sau shutdown và không lộ secrets trong artifacts.

**Why this priority**: MCP đưa external processes/network vào app lifecycle hiện hữu.

**Independent Test**: Contract tests cho timeout, disconnect, malformed result, cancellation, disable/delete mid-run và disposal trên cả hai transports.

**Acceptance Scenarios**:

1. **Given** server chết giữa call, **When** lỗi được trả về, **Then** run/audit có lỗi đã redact và manager vẫn phục vụ servers khác.
2. **Given** app đóng với stdio child đang mở, **When** dispose hoàn tất, **Then** child do app sở hữu không còn chạy.
3. **Given** dummy secret trong header/env/arguments, **When** inspect logs/audit/evidence, **Then** secret value không xuất hiện.
4. **Given** oversized hoặc unsupported content, **When** nhận result, **Then** budget/error behavior đúng và không làm treo app.

### Edge Cases

- Settings JSON hỏng vẫn theo `AppSettings.LoadOrDefault`; không khởi chạy bất kỳ stdio process nào từ config không load được.
- Server ON nhưng không có tool ON không cần kết nối chỉ để tạo agent snapshot.
- Discovery thay đổi giữa hai runs: new tool OFF, removed tool unavailable, reappearing tool khôi phục preference cũ.
- Disable/delete đúng lúc model đã phát tool-call request phải được kiểm tra lại tại invocation boundary.
- Duplicate tool ids, overlong ids, invalid URL/working directory và non-HTTPS remote URL bị reject rõ nguyên nhân.
- Tool timeout/cancellation không được làm scheduler fault hoặc giữ global agent-run lease sau `finally`.
- Một server lỗi không được làm mất built-in tools hoặc audit của các servers khác.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: System MUST create/edit/delete/validate global MCP server definitions for stdio and Streamable HTTP.
- **FR-002**: System MUST provide independent persisted server and per-tool ON/OFF controls; new tools MUST default OFF.
- **FR-003**: System MUST discover tools over both transports and assign deterministic collision-free namespaced identities.
- **FR-004**: System MUST merge only enabled MCP tools with existing built-in agent tools without changing no-MCP behavior.
- **FR-005**: System MUST snapshot tool lists per run and recheck current deny policy immediately before every invocation.
- **FR-006**: Interactive parent MUST receive globally enabled tools; delegated children MUST receive none.
- **FR-007**: Automation MUST receive only MCP tools present in both its skill manifest and global enabled set, failing before model invocation on required stale/denied ids.
- **FR-008**: System MUST bound connection/call time, logs, result/audit sizes and propagate cancellation.
- **FR-009**: System MUST dispose HTTP sessions and owned stdio process trees on reconnect/delete/shutdown without affecting unrelated processes.
- **FR-010**: System MUST isolate server-specific failures and preserve existing agent/automation locks and scheduler liveness.
- **FR-011**: System MUST persist per-project redacted MCP call audits linked to session and optional automation run.
- **FR-012**: UI MUST show configuration, connection state, tool permissions and actionable errors without exposing secret values.
- **FR-013**: Real local test servers MUST exercise the same discovery/call/failure contract on stdio and Streamable HTTP.
- **FR-014**: Real-model acceptance MUST complete an actual MCP tool call on each transport and save non-secret artifacts.
- **FR-015**: Existing 295 tests MUST remain green together with new tests; Windows/Linux builds and final review gates remain mandatory.

### Key Entities

- **McpServerDefinition**: global identity, display name, enabled state, transport-specific config, timeouts and enabled tool ids.
- **McpToolDescriptor**: server id, original/exposed names, description/schema, discovered state and effective enabled state.
- **McpConnection**: one server runtime session, optional owned process, health and disposal lifecycle.
- **McpCallAudit**: project/session/run linkage, tool identity, timing, redacted previews and terminal status/error.
- **Skill tool allowlist**: built-in names plus zero or more namespaced MCP ids used to narrow Automation permissions.

## Success Criteria *(mandatory)*

- **SC-001**: The same deterministic tool contract passes discovery, invocation, timeout/disconnect and disposal tests on **both** stdio and Streamable HTTP.
- **SC-002**: 100% of tested server-OFF, tool-OFF, new-tool and mid-run-disable invocations are denied; no cross-project override exists.
- **SC-003**: Real local model completes one actual MCP call per transport with matching session/audit artifacts and no committed secrets.
- **SC-004**: Automation tests prove skill intersection and fail-closed stale/denied behavior; delegated child tests prove zero MCP tools.
- **SC-005**: Full old+new suite passes; npm and sequential Windows/Linux builds have 0 errors; no-MCP behavior remains unchanged.
- **SC-006**: OCR Delegate and focused security review have no Critical/Important finding open; evidence is complete without screenshots.

## Assumptions & Constraints

- MCP servers are explicitly configured and trusted by the single local user; stdio code execution itself is not sandboxed.
- Local OpenAI-compatible model supports function calling; deterministic fake chat clients remain useful for contract tests but do not replace real acceptance.
- MCP tool discovery/calls happen while app is open; no background service survives app shutdown.
- Core remains net10-only without MAUI/ASP.NET references. HTTP test hosting belongs to test tooling.
- Secrets may be persisted in local app settings consistently with existing LLM settings, but UI/evidence/audit must never reveal their values. OS keychain integration is deferred.
- Exact SDK version, test-server project shape and internal API signatures belong to technical plan after compatibility verification.

## Builder Calls và phần còn lại cho technical plan

Các lựa chọn sau là proposal của builder, không phải yêu cầu user phát biểu riêng: dedicated `/mcp` page, reserved `mcp__` naming, numeric limits/timeouts, HTTPS-except-loopback rule, settings-based secret storage, redacted previews, lazy connection khi có enabled tools, và fail-closed Automation trước model call.

Technical plan được quyền chọn concrete SDK APIs, lock/snapshot implementation, test server hosting và internal file/class names. Nó không được đổi các User Decisions, hai transport acceptances, global two-level permissions, child exclusion hoặc skill-scoped Automation nếu không quay lại cập nhật Spec Kit với user.

---

# F01 Addendum — OS-enforced Process Ownership (Approved 2026-12-09)

**Builder check:** 2026-12-09 — nested-job acceptance và Linux degraded behavior đã được làm rõ; không còn câu hỏi mở. User đã duyệt design cuối.

## Intent và phạm vi

User chọn **A — OS-enforced process ownership** sau khi ba managed cleanup approaches vẫn có race. Mục tiêu là MCP stdio root và descendants không thể sống sót chỉ vì start/publish/abort/cleanup timing, đồng thờ i host shutdown vẫn có bounded graceful backstop 5 giây. Hard guarantee không được dựa vào `ProcessExit`, timeout, `Process.Kill` hoặc pipe EOF.

**Windows là release gate và phải có hard guarantee. Linux tiếp tục theo constraint best-effort của project; không tuyên bố tương đương Windows.** Full Linux descendant guarantee qua systemd/cgroup là công việc vận hành riêng, không nằm trong bugfix này.

## Approaches

### A — OS-enforced ownership (user đã chọn)

Windows dùng Job Object với atomic assignment trước initial thread. Linux dùng direct OS launch primitives theo khả năng hiện có và ghi rõ giới hạn descendants. Managed graceful cleanup vẫn chạy nhưng không còn là bảo đảm cuối cùng.

### B — Chặn shutdown tới khi managed cleanup hoàn tất

Bị loại vì bỏ bounded 5 giây và có thể làm app không bao giờ đóng khi starter/kill bị treo.

### C — Best-effort managed cleanup trên cả hai OS

Bị loại cho Windows vì vẫn chấp nhận orphan processes, trái yêu cầu F01.

## Windows design — hard guarantee bắt buộc

- Thay đường launch `Process.Start` bằng một focused **Windows owned-process launcher** dùng C# P/Invoke `kernel32`; không C/C++ hoặc NuGet dependency mới.
- Mỗi MCP server có một **unnamed, non-inherited Job handle** với `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`. Không bật `BREAKAWAY_OK` hoặc `SILENT_BREAKAWAY_OK`; descendants qua normal `CreateProcess` kế thừa Job.
- Tạo stdio pipes với đúng child ends inheritable. `STARTUPINFOEX` dùng đồng thờ i:
  - `PROC_THREAD_ATTRIBUTE_JOB_LIST` để kernel gán Job trước initial thread, tránh cả cửa sổ `CreateProcess → AssignProcessToJobObject`.
  - `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` chỉ cho phép đúng ba stdio child handles; Job handle không nằm trong list.
  - `CREATE_SUSPENDED | EXTENDED_STARTUPINFO_PRESENT` và `STARTF_USESTDHANDLES` để publish process/stdio state trước `ResumeThread`.
- Sau `CreateProcessW`, parent đóng child ends, publish ownership rồi mới `ResumeThread`. Mọi failure trước/sau resume phải giữ Job ownership và kết thúc bằng `TerminateJobObject` hoặc đóng last Job handle.
- Launcher trả một owned-process abstraction có process/job handles, PID và stdio streams. Hard cleanup dùng `TerminateJobObject` và wait process handle; không dựa vào PID tree enumeration hoặc process name.
- `Disposed`/factory untrack chỉ xảy ra sau khi Job termination và process-handle exit được xác nhận. Nếu managed cleanup lỗi, Job vẫn được giữ trong host; không untrack như thể đã an toàn.
- Job handle không được truyền cho descendants. Khi host exit/crash, kernel đóng last handle và kill toàn bộ processes trong Job/child Jobs độc lập với managed continuations.
- Host đã nằm trong **một outer Job tương thích nesting** vẫn phải launch được và có test tương ứng. Nếu outer Job có limits khiến nested assignment không hợp lệ (ví dụ `JobObjectBasicUIRestrictions`), launch phải báo lỗi rõ nguyên nhân; không fallback ra ngoài Job và không hứa hỗ trợ mọi outer Job. Descendants tạo qua `Win32_Process.Create`/WMI là ngoại lệ Microsoft-documented, không phải claim của bugfix này.

## Linux design — best-effort, không hard guarantee

- Giữ direct exec, không shell. Dùng `setsid` + `setpriv --pdeathsig SIGKILL -- <command>` từ một dedicated long-lived spawning thread, với capability probe cho hai OS tools.
- **User chọn fail-fast:** nếu thiếu `setsid`/`setpriv`, probe/launch thất bại hoặc binary không hỗ trợ `--pdeathsig`, stdio không được khởi chạy. UI/error phải nêu rõ thiếu prerequisite và hướng dẫn cài `util-linux`; HTTP MCP tiếp tục bình thường. Không fallback về `Process.Start` unmanaged.
- `PR_SET_PDEATHSIG` chỉ bảo vệ direct root khi spawning thread/process chết. Descendants/fork resets, credential changes, parent-before-arm race và `setsid/setpgid` escape vẫn là giới hạn.
- Process-group kill khi graceful/abort tiếp tục là best-effort. Không ghi nhận full descendant guarantee và không đưa `cgroup`/systemd dependency ngầm vào bugfix này.
- Nếu cần hard guarantee Linux sau này: host phải chạy dưới systemd user service (`ExitType=main`, `KillMode=mixed`) hoặc delegated cgroup-v2 + external reaper. Đây là feature vận hành riêng cần user chọn riêng.

## Managed lifecycle sau OS ownership

- Start/publication/abort vẫn phải serialized để streams và policy state nhất quán, nhưng OS ownership thay thế vai trò “cầu may” của timeout. Không được trả success/Disposed khi process còn owned và chưa exit trên Windows.
- Graceful manager shutdown giữ thứ tự Automation → MCP và backstop 5 giây. Process-exit hard cleanup của OS nằm ngoài backstop; host không cần chờ continuation managed để kernel thu Job.
- HTTP servers không do CreatorFlow sở hữu không bị gán Job hoặc kill. Không thay đổi explicit Streamable HTTP, no-shell, curated environment, tool policy, redaction hay skill scope.

## Acceptance bắt buộc

1. **Deterministic Windows creation regression:** abort giữa create/publish/resume; Job đã sở hữu process trước initial thread và root/child đều exit trước untrack.
2. **Real parent-death regression:** một helper host launch MCP root có children/grandchildren rồi bị `TerminateProcess` mà không chạy managed cleanup. Sau host death, toàn bộ members của Job phải exit; không dùng fixture cleanup làm bằng chứng.
3. **Fault matrix:** trước/sau publish, trước/sau resume, stdio vẫn mở, child đang fork liên tục, repeated abort và graceful-first/process-exit-second. Host backstop ≤5 giây nhưng OS cleanup không phụ thuộc nó.
4. **Nested Job và handle isolation:** host trong Job khác vẫn launch được; unrelated handles/secrets không bị inherit; Job handle không bị child giữ.
5. **Compatibility:** direct argument list/UTF-8 stdio, existing lifecycle/connection/policy tests, full DEFAULT suite, npm và Windows/Linux builds. Linux chỉ compile-check trừ khi có WSL runtime evidence.
6. **Real acceptance:** stdio + HTTP với real model, một echo/Done mỗi transport, PID/Job/process cleanup và recursive secret scans. Review phải kiểm tra cả host-death test, không chỉ managed Abort test.

## Constraints ghi rõ

- Không tuyên bố chống được power loss toàn hệ thống, WMI-created descendants, setuid/capability escapes trên Linux hoặc processes do app không sở hữu.
- Native interop phải có focused boundary, safe handle ownership và comments đủ để review; không sao chép toàn bộ .NET runtime Process implementation.
- Nếu Windows native launcher không thể giữ stdio/Job/HandleList contracts bằng tests, bugfix chưa hoàn tất; không quay lại managed timeout patches.
