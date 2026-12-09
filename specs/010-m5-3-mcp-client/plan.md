# M5.3 MCP Client Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** CreatorFlow dùng MCP tools từ stdio và Streamable HTTP servers với global server/tool permissions, interactive + skill-scoped Automation, audit và dual-transport real acceptance.

**Architecture:** `McpConfigurationStore` giữ immutable global snapshots; `McpConnectionManager` sở hữu SDK sessions/stdio processes; `McpToolGateway` tạo per-run tool snapshots. `McpPolicyTool : DelegatingAIFunction` bọc `McpClientTool.WithName(...)`, recheck deny-policy tại invocation, apply timeout/result budget và ghi redacted audit. Core không reference ASP.NET; một `CreatorFlow.McpTestServer` console/Web project riêng phục vụ contract tests trên cả hai transports.

**Tech Stack:** .NET 10/C#, Microsoft.Extensions.AI 11.0.1, **ModelContextProtocol.Core 2.4.1**, ModelContextProtocol + AspNetCore 2.4.1 (test server only), xunit v3, Razor/Blazor, local OpenAI-compatible LLM.

**Spec:** [spec.md](./spec.md) — design đã được user duyệt 2026-12-07.

## Global Constraints

- Core net10.0 thuần, không MAUI/ASP.NET; identifiers English + XML docs; docs/UI tiếng Việt; không tạo worktree.
- Pin `ModelContextProtocol.Core` **2.4.1** ở Core; `ModelContextProtocol` và `ModelContextProtocol.AspNetCore` **2.4.1** chỉ ở `CreatorFlow.McpTestServer`/test tooling.
- Cả stdio và Streamable HTTP là bắt buộc; HTTP client phải set `HttpTransportMode.StreamableHttp`, **không `AutoDetect`**, không legacy SSE fallback.
- stdio: direct `ProcessStartInfo` + `ArgumentList`, `UseShellExecute=false`, no `cmd.exe`/shell; dùng SDK `StreamClientTransport` cho protocol streams. Không dùng `StdioClientTransport` vì SDK 2.4.1 tự bọc non-cmd commands bằng `cmd.exe /c` trên Windows. Vẫn dùng `StdioClientTransportOptions.GetDefaultEnvironmentVariables()` rồi overlay configured values, không inherit parent environment.
- HTTP remote phải HTTPS; plain HTTP chỉ loopback. HTTP test server bind loopback dynamic port, stateless, `AllowedHosts=localhost;127.0.0.1;[::1]`, không CORS.
- Global config: tối đa 16 servers, 128 discovered tools/server, 256 enabled MCP tools; server id `a-z0-9-` ≤32; exposed id `mcp__<serverId>__<originalToolName>` ≤128, Ordinal unique, không silent rename.
- Server OFF giữ tool preferences; tool mới OFF. Per-run list là snapshot, nhưng disable/delete/transport replacement phải chặn invocation tiếp theo ngay tại wrapper.
- Connect timeout mặc định 15s (1–300s), call timeout mặc định 60s (1–3600s); result budget 65,536 UTF-8 bytes (oversize = explicit error), audit previews 4,000 chars; stderr/health logs bounded.
- Interactive parent nhận globally enabled tools; delegated child giữ read-only built-ins, không MCP. Automation chỉ nhận `skill.tools ∩ globallyEnabledTools`; required stale/denied ids fail trước model call.
- Không thay scheduler/global agent-run lock/delegation semantics; không cấu hình MCP → behavior và 295 tests hiện hữu nguyên trạng.
- Evidence không screenshot; secrets không vào logs/artifacts; `npm run build` trước app builds; tests bằng `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj`; .NET builds chạy tuần tự.

## Research Decisions

- **SDK 2.4.1:** NuGet có `net10.0` assets; phụ thuộc `Microsoft.Extensions.AI.Abstractions >=10.11.0`, tương thích direct AI 11.0.1. Không nâng/hạ AI packages hiện hữu chỉ vì MCP.
- **`McpClientTool.WithName`:** đổi model-facing name nhưng vẫn gọi original protocol tool name; tránh viết lại JSON schema/call serialization.
- **`DelegatingAIFunction.InvokeCoreAsync(AIFunctionArguments, CancellationToken)`:** là trusted seam để deny/timeout/audit trước và sau inner invocation.
- **stdio environment:** SDK mặc định inherit toàn bộ parent env có thể rò credentials; curated defaults + explicit overlay là bắt buộc.
- **Windows no-shell:** source SDK 2.4.1 xác nhận `StdioClientTransport` bọc non-cmd commands bằng `cmd.exe /c`. CreatorFlow phải launch direct process và chỉ dùng SDK `StreamClientTransport(serverInput,serverOutput)` phía protocol; không thay đổi spec để chấp nhận shell.
- **Test server:** console executable chạy `--transport stdio` và ASP.NET mode `--transport http --urls http://127.0.0.1:0`; HTTP in một dòng `READY <url>` để fixture lấy dynamic endpoint. Test logs/stderr không dùng protocol stdout ở stdio mode.

## Review Focus

- SDK `AutoDetect` âm thầm xuống legacy SSE → contract test phải chứng minh explicit Streamable HTTP và reject SSE-only endpoint (T002).
- Parent `OPENAI_API_KEY`/tokens bị stdio child kế thừa → options test và real dummy-secret test phải chứng minh chỉ curated/configured env được forward (T004).
- Model đã emit call nhưng user disable trước invocation → inner `McpClientTool` phải có **0 calls**, audit `denied` (T003).
- Duplicate/overlong tool id hoặc discovery drift → fail closed, new tool OFF, reappearing identity khôi phục preference (T001/T003).
- Server timeout/disconnect làm treo lease/scheduler hoặc process sống sau shutdown → terminal audit + lock release + idempotent disposal tests (T004/T006/T007).
- Header/env/arguments/result chứa dummy secret hoặc >64KiB → redaction/budget tests, secret scan toàn evidence (T003/T008).

---

### Task 1: Global MCP configuration, validation và tool identity

**Files:**
- Create: `CreatorFlow.Core/Mcp/{McpTransportType,McpServerDefinition,McpServerValidator,McpConfigurationStore,McpToolNaming}.cs`
- Modify: `CreatorFlow.Core/Workspace/AppSettings.cs`
- Test: `CreatorFlow.Test/McpConfigurationTests.cs`

**Interfaces:**
- `McpServerDefinition`: `Id`, `Name`, `Enabled`, `Transport`, `Command`, `Arguments`, `WorkingDirectory`, `Environment`, `Url`, `Headers`, `EnabledTools`, `ConnectTimeoutSeconds=15`, `CallTimeoutSeconds=60`; `Arguments/EnabledTools` là `List<string>`, `Environment/Headers` là `Dictionary<string,string>`, transport-only fields nullable.
- `McpServerValidator.ValidateAndNormalize(McpServerDefinition server)`; trims scalar config và reject invalid/irrelevant fields.
- `McpConfigurationStore(AppSettings)`: `List()`, `GetRequired(id)`, `Save(definition)`, `Delete(id)`, `SetEnabled(id,bool)`, `SetToolEnabled(id,exposedToolId,bool)`; mọi input/output đều deep-clone, Save toàn bộ là all-or-nothing.
- `McpToolNaming.Create(serverId,originalToolName) → string`, `IsValidExposedId(string?) → bool`, `TryGetServerId(exposedId) → string?`.

- [ ] **Step 1 — RED:** viết tests cho legacy settings (`mcpServers` absent/null), deep-clone snapshots, duplicate ids, >16 servers, invalid stdio/http fields, remote plain HTTP, timeout bounds, >128 tools, >256 enabled tools, naming collisions/overlong/invalid names và new-tool/server-OFF preference semantics.
- [ ] **Step 2 — chạy `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj -- --filter "FullyQualifiedName~McpConfigurationTests"`**, xác nhận FAIL do types chưa tồn tại/behavior thiếu.
- [ ] **Step 3 — implement** model/validator/store/naming theo Global Constraints; `AppSettings.McpServers` mặc định empty và null-safe khi load legacy JSON.
- [ ] **Step 4 — focused + full suite**, xác nhận GREEN và không đổi existing AppSettings round-trips.
- [ ] **Step 5 — commit `feat(m5): add global MCP configuration and policy models`.**

### Task 2: SDK sessions, real dual-transport test server và discovery

**Files:**
- Create: `CreatorFlow.Core/Mcp/{McpToolDescriptor,McpDiscoveryResult,IMcpClientSession,IMcpClientSessionFactory,DirectStdioClientTransport,SdkMcpClientSession,SdkMcpClientSessionFactory,McpConnectionManager}.cs`
- Create: `CreatorFlow.McpTestServer/{CreatorFlow.McpTestServer.csproj,Program.cs,AcceptanceTools.cs}`
- Modify: `CreatorFlow.Core/CreatorFlow.Core.csproj`, `CreatorFlow.Test/CreatorFlow.Test.csproj`, `CreatorFlow.slnx`
- Test: `CreatorFlow.Test/Mcp/{McpTransportFixture.cs,McpConnectionContractTests.cs}`

**Interfaces:**
- `McpToolDescriptor`: `ServerId`, `OriginalName`, `ExposedId`, `Description`, `Enabled`; `McpDiscoveryResult`: `ServerId`, `Tools`, nullable `Error`.
- `IMcpClientSession : IAsyncDisposable`: `ListToolsAsync(CancellationToken) → Task<IReadOnlyList<McpClientTool>>`.
- `IMcpClientSessionFactory.ConnectAsync(McpServerDefinition,CancellationToken) → Task<IMcpClientSession>`; production implementation dùng `McpClient.CreateAsync`.
- `McpConnectionManager(McpConfigurationStore)`; internal constructor nhận factory cho unit seams.
- `TestConnectionAsync(serverId,ct)` cho phép test disabled config nhưng không expose tools; `DiscoverAsync(serverId,ct)` yêu cầu server ON; cả hai trả `McpDiscoveryResult`.
- Test server tools: `echo`, `wait`, `fail`, `large_text`, `context_value`, `process_id`; cùng assembly/tools ở hai modes.

- [ ] **Step 1 — test tooling:** tạo test server net10 với SDK 2.4.1; stdio logs chỉ stderr, HTTP stateless loopback dynamic port + host filtering. Test project reference test server với `ReferenceOutputAssembly=false`; fixture resolve built DLL và luôn kill server fixture trong `finally`.
- [ ] **Step 2 — RED:** viết `[Theory]` cho `stdio` và `http`: initialize/list exact tool set/call `echo` với unique token/dispose; thêm captured-options tests cho explicit `StreamableHttp`, no shell và HTTPS rules. Viết SSE-only endpoint rejection test.
- [ ] **Step 3 — chạy focused `McpConnectionContractTests`**, xác nhận client FAIL trên cả hai data rows trước implementation.
- [ ] **Step 4 — implement** SDK factory/session/manager: stdio direct `ProcessStartInfo` (`UseShellExecute=false`, exact `ArgumentList`, curated env + explicit overlay) + `StreamClientTransport`, bounded shutdown 10s; HTTP `HttpClientTransportOptions.TransportMode=StreamableHttp`; one cached session/server và deterministic discovery validation.
- [ ] **Step 5 — chạy cả contract rows + full suite**, xác nhận GREEN; test server project không được production project nào reference.
- [ ] **Step 6 — commit `feat(m5): connect MCP clients over stdio and HTTP`.**

### Task 3: Policy-wrapped tools, bounded results và redacted audit

**Files:**
- Create: `CreatorFlow.Core/Mcp/{McpToolSnapshot,McpPolicyTool,McpToolGateway,McpCallAudit,McpCallAuditStore,McpRedactor,McpResultBudget}.cs`
- Test: `CreatorFlow.Test/{McpPolicyToolTests,McpToolGatewayTests,McpCallAuditStoreTests}.cs`

**Interfaces:**
- `McpToolSnapshot(IReadOnlyList<AITool> Tools, IReadOnlyList<string> Warnings, IReadOnlyList<string> ExcludedTools, IReadOnlyList<string> Failures)`.
- `McpToolGateway.CreateInteractiveSnapshotAsync(IWorkspaceFiles files,string sessionId,ct)` và `CreateAutomationSnapshotAsync(IWorkspaceFiles files,string sessionId,string automationRunId,IEnumerable<string> requestedToolIds,ct)`.
- `McpPolicyTool : DelegatingAIFunction`: constructor nhận `McpClientTool inner`, `exposedId`, `Func<bool> isInvocationAllowed`, `TimeSpan callTimeout`, `McpCallAuditStore`, `McpCallAuditContext`; base nhận `inner.WithName(exposedId)`.
- `InvokeCoreAsync(AIFunctionArguments,CancellationToken)`: deny trước inner call, linked timeout, call/result audit trong `finally`, `McpResultBudget.EnsureWithinBudget(result)` với 65,536 bytes.
- `McpCallAuditContext(string SessionId,string? AutomationRunId)` nằm cùng `McpCallAudit.cs`; `McpCallAuditStore.SaveAsync/ListAsync/ListBySessionAsync`; audit enum `Done|Error|Denied`, liên kết session/run và original/exposed names.

- [ ] **Step 1 — RED:** tests cho interactive global set, Automation intersection/failures, sorted deterministic tools, mid-run disable với inner call count **0**, new/removed/reappearing tools, timeout, oversized result, unsupported content error và redacted dummy secret trong args/result/error.
- [ ] **Step 2 — chạy focused tests**, xác nhận FAIL; đặc biệt giữ test disable sau khi snapshot đã tạo.
- [ ] **Step 3 — implement** gateway/wrapper/result guard/store/redactor; Automation có bất kỳ required MCP id denied/unavailable thì `Failures` non-empty và `Tools=[]`; interactive đưa lý do vào `Warnings` và tiếp tục built-ins.
- [ ] **Step 4 — focused + full suite + both transport contract tests**, xác nhận GREEN; audit previews ≤4,000 chars và không có dummy secret.
- [ ] **Step 5 — commit `feat(m5): enforce MCP tool policy and audit`.**

### Task 4: Connection reload, failure isolation và owned-process disposal

**Files:**
- Modify: `CreatorFlow.Core/Mcp/{McpConnectionManager,SdkMcpClientSessionFactory,McpToolGateway}.cs`
- Modify: `CreatorFlow.McpTestServer/{Program.cs,AcceptanceTools.cs}` chỉ khi failure fixtures cần thêm.
- Test: `CreatorFlow.Test/Mcp/{McpLifecycleTests.cs,McpConnectionContractTests.cs}`

**Interfaces:**
- `McpConnectionManager.ReloadAsync(ct)`, `DisconnectAsync(serverId,ct)`, `DisposeAsync()` đều idempotent.
- Internal `IsInvocationAllowed(ConnectionState,exposedToolId)` chỉ true khi state vẫn current, server/tool ON và config identity không đổi; wrapper từ T003 dùng guard này.
- `ReloadAsync` dispose removed/disabled/transport-changed states; thay đổi chỉ tool preference không reconnect.

- [ ] **Step 1 — RED:** tests cho timeout/cancellation/disconnect trên cả hai transports, một server lỗi không chặn server kia, command/URL replacement, disable/delete giữa run, no-op tool toggle không reconnect và repeated dispose.
- [ ] **Step 2 — RED security/lifecycle:** captured stdio options không inherit parent dummy credential; real child đọc được configured dummy value nhưng không đọc parent-only secret. `process_id` chứng minh owned child và descendants không còn sau dispose.
- [ ] **Step 3 — chạy focused tests**, xác nhận failures đúng nguyên nhân, không tăng timeout để che lỗi.
- [ ] **Step 4 — implement** per-server ordered lifecycle, bounded stderr/health, reconnect/dispose và terminal error isolation; không giữ lock chờ I/O vô hạn.
- [ ] **Step 5 — focused + full suite**, xác nhận GREEN, không process test nào sót lại và scheduler tests hiện hữu vẫn pass.
- [ ] **Step 6 — commit `fix(m5): harden MCP connection lifecycle`.**

### Task 5: Interactive parent integration và service registration

**Files:**
- Modify: `CreatorFlow.Core/Agents/AgentTooling.cs`, `CreatorFlow.UI/Components/Canvas/AgentChat.razor`
- Modify: `CreatorFlow.App/MauiProgram.cs`, `CreatorFlow.App.Linux/MauiProgram.cs`
- Test: `CreatorFlow.Test/{AgentToolingTests,AgentDelegationServiceTests}.cs`

**Interfaces:**
- `AgentTooling.MergeTools(IEnumerable<AITool> builtInTools,IEnumerable<AITool> mcpTools) → List<AITool>`; built-ins giữ order, MCP sort theo exposed id, duplicate name = error.
- Hosts đăng ký singleton `McpConfigurationStore`, `McpConnectionManager`, `McpToolGateway`; `McpConnectionManager` lazy, không tự start process khi app start nếu không có enabled tools.
- AgentChat dùng `CreateInteractiveSnapshotAsync` trong agent-run lease, merge tools và hiển thị warnings riêng; delegation constructor/tool set không đổi.

- [ ] **Step 1 — RED:** merge tests cho no-MCP backward compatibility, deterministic order/collision; integration seam chứng minh parent nhận MCP snapshot còn `AgentDelegationService.CreateReadOnlyTools` vẫn đúng 3 built-ins và 0 MCP.
- [ ] **Step 2 — implement** merge + AgentChat warnings/snapshot; không gửi MCP ids vào built-in registry và không làm mất storyboard preview rollback/global lease.
- [ ] **Step 3 — đăng ký services ở cả hai hosts**, giữ `AutomationManager.Start()` một lần; không config MCP thì snapshot empty.
- [ ] **Step 4 — focused + full suite + npm + Windows/Linux builds tuần tự**, xác nhận GREEN/0 errors.
- [ ] **Step 5 — commit `feat(m5): expose MCP tools to interactive parent`.**

### Task 6: Skill manifest và skill-scoped Automation

**Files:**
- Modify: `CreatorFlow.Core/Skills/{SkillInstructionsBuilder,SkillLibrary}.cs`, `CreatorFlow.Core/Automations/AutomationManager.cs`
- Test: `CreatorFlow.Test/{SkillInstructionsBuilderTests,SkillLibraryTests,AutomationManagerTests}.cs`

**Interfaces:**
- `SkillInstructionsBuilder.IsKnownTool` chấp nhận built-in hoặc `McpToolNaming.IsValidExposedId`; `BuildTools` trả built-ins theo legacy order rồi MCP ids Ordinal distinct.
- `AutomationManager(ProjectStore,IChatClient,McpToolGateway? mcpTools=null)`; internal clock constructor giữ compatible và nhận optional gateway sau `utcNow`.
- Trước model call: tách requested MCP ids, gọi `CreateAutomationSnapshotAsync`; `ExcludedTools = delegate_task + snapshot.ExcludedTools` distinct; `Failures` non-empty → run `Error`, không tạo model request.

- [ ] **Step 1 — RED:** skill manifest accepts valid/rejects malformed MCP ids; BuildTools order; Automation allowed intersection, globally OFF/stale/missing gateway fail trước model, no-MCP skill không nhận global MCP tools, error vẫn release lock và next schedule đúng.
- [ ] **Step 2 — chạy focused tests**, xác nhận FAIL; giữ toàn bộ existing Automation tests làm backward-compat gate.
- [ ] **Step 3 — implement** validation/builder/manager integration; không cho `delegate_task` hoặc child delegation thay đổi, không auto fallback tool.
- [ ] **Step 4 — focused + full suite**, xác nhận GREEN và không có duplicate run/backlog mới.
- [ ] **Step 5 — commit `feat(m5): scope automation MCP tools through skills`.**

### Task 7: `/mcp` management UI và host shutdown

**Files:**
- Create: `CreatorFlow.UI/Components/Pages/{Mcp.razor,Mcp.razor.css}`
- Modify: `CreatorFlow.UI/Components/Layout/NavMenu.razor`
- Modify: `CreatorFlow.App/{MauiProgram.cs,App.xaml.cs}`, `CreatorFlow.App.Linux/{MauiProgram.cs,App.cs}`
- Modify/Create: focused shutdown tests nếu coordinator được tách khỏi host.

**Interfaces:**
- UI chỉ mutate qua `McpConfigurationStore`; sau Save/Delete/transport change gọi `McpConnectionManager.ReloadAsync`; `TestConnectionAsync` không bật server/tools.
- `/mcp` không project selector; server list + editor + tool list + recent audit/errors; audit được aggregate qua `ProjectStore.ListProjects()` và mỗi entry có project label; secrets dùng password inputs và không render lại value vào status/audit.
- Window `Destroying` + process-exit backstop: dừng `AutomationManager` trước rồi `McpConnectionManager.DisposeAsync`; shutdown một lần, bounded wait 5s ở synchronous process-exit path.

- [ ] **Step 1:** implement Studio Dark responsive page theo spec wireframe: add/edit/delete stdio/HTTP, server switch, refresh/discover, từng tool switch, saved preferences, connection errors và permission rail; mọi mutation validate và surface lỗi.
- [ ] **Step 2:** implement host shutdown hooks ở cả `App` heads, idempotent và không block vô hạn; không kill HTTP server/process không thuộc app sở hữu.
- [ ] **Step 3 — chạy focused config/lifecycle tests + full suite**, xác nhận GREEN.
- [ ] **Step 4 — `npm run build` rồi Windows/Linux builds tuần tự**, xác nhận 0 warnings/errors từ thay đổi mới; tự review keyboard focus, responsive một cột và secret fields.
- [ ] **Step 5 — commit `feat(m5): add MCP management and shutdown lifecycle`.**

### Task 8: Real-model acceptance trên cả hai transports

**Files:**
- Create: `specs/010-m5-3-mcp-client/run-real-acceptance.ps1`
- Create: `specs/010-m5-3-mcp-client/evidence/{stdio,http}/`

**Interfaces:**
- Script tạo temporary console harness net10 reference `CreatorFlow.Core`; đọc LLM config từ `data/settings.json` mà không in/commit secrets; dùng temp workspace dưới approved temp root và test server thật từ T002.

- [ ] **Step 1:** script chạy từng transport với server id `acceptance`, chỉ `echo` ON và unique message/token. Prompt yêu cầu model gọi `mcp__acceptance__echo` đúng một lần rồi trả kết quả.
- [ ] **Step 2:** assert đúng một audit `Done`, original tool `echo`, session/response chứa token, không có denied/failure call; dispose manager và xác nhận stdio PID kết thúc.
- [ ] **Step 3:** lưu mỗi transport: sanitized `server.json`, `discovered-tools.json`, `agent-session.json`, `mcp-call.json`, `acceptance.log`, `verification.json`; force-add logs và secret-scan cả source evidence lẫn temp logs trước commit.
- [ ] **Step 4 — chạy script lần lượt `--transport stdio` và `--transport http`**, đọc verification JSON để xác nhận cả hai PASS; không thay bằng mock hoặc bỏ qua transport lỗi.
- [ ] **Step 5 — commit `test(m5): add dual transport MCP model evidence`.**

### Task 9: Full verification, whole-branch/security review và convergence

**Files:**
- Modify: `specs/010-m5-3-mcp-client/{tasks.md,checklists/requirements.md}`
- Create: `docs/reviews/2026-12-07-m5-3-ocr-delegate-review.md`

- [ ] **Step 1:** chạy `npm run build` → full native xUnit → Windows app build → Linux head build tuần tự; ghi exact totals/log paths và cleanup mọi test process.
- [ ] **Step 2:** kiểm tra no-MCP backward compatibility, dual-transport evidence, process list và secret scan; chạy lại real acceptance nếu source liên quan đã đổi sau T008.
- [ ] **Step 3:** whole-branch OCR Delegate + focused security review cho stdio env/process ownership, SSE downgrade, HTTPS, invocation deny race, skill scope, result bounds, redaction và shutdown. Fix Critical/Important bằng regression tests rồi scoped re-review.
- [ ] **Step 4:** cập nhật tasks/checklist/final review, commit `docs(m5): complete MCP client review and convergence`; working tree sạch, chưa merge/push nếu user chưa chọn.

## File Structure

```text
CreatorFlow.Core/Mcp/          # config, SDK sessions, gateway/policy, bounded audit
CreatorFlow.McpTestServer/     # disposable real stdio/HTTP server; no production reference
CreatorFlow.Test/Mcp/          # shared transport fixture + contract/lifecycle tests
CreatorFlow.UI/Components/Pages/ # Mcp.razor(.css) và navigation integration
specs/010-m5-3-mcp-client/     # single spec/plan/tasks/evidence source
```

## Self-Review

- **Spec coverage:** FR-001/002 → T001/T007; FR-003/013 → T002; FR-004/005/008/011 → T003/T005; FR-006 → T005; FR-007 → T006; FR-009/010 → T004/T007; FR-012 → T007; FR-014 → T008; FR-015/SC-006 → T009.
- **Type consistency:** `McpToolSnapshot`, gateway signatures và optional `McpToolGateway` được dùng cùng tên ở T003/T005/T006/T008; wrapper dùng đúng `AIFunctionArguments` và `McpClientTool.WithName`.
- **Review focus:** SSE downgrade, environment inheritance, mid-run deny, identity drift, failure/lease/process cleanup và secret/output bounds đều có owning task/tests.
- **Proportion:** plan giữ signatures/assertions/commands, không viết method bodies; test server và acceptance script là test tooling, không mở production subsystem mới.

---

# F01 OS-enforced Process Ownership Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Windows MCP stdio root/descendants được OS kill khi CreatorFlow exit/crash, còn Linux fail-fast nếu không có parent-death prerequisites; không còn lifecycle dựa vào timeout để che orphan processes.

**Architecture:** Một `IOwnedProcess` abstraction cung cấp PID/stdio/exit/kill. Windows dùng C# P/Invoke `CreateProcessW` với Job+Handle lists và `CREATE_SUSPENDED`; Linux dùng direct `setsid` + `setpriv --pdeathsig` với fail-fast. `DirectStdioClientTransport` tiếp tục protocol/cleanup policy nhưng thao tác qua abstraction, không còn sở hữu raw `Process` launch trên Windows.

**Tech Stack:** .NET 10/C#, C# P/Invoke kernel32, Windows Job Objects/STARTUPINFOEX, Linux `setsid`/`setpriv` (util-linux), ModelContextProtocol.Core 2.4.1, xunit v3.

**Spec:** [spec.md](./spec.md) — `F01 Addendum — OS-enforced Process Ownership (Approved 2026-12-09)`.

## Global Constraints

- Windows hard guarantee: gán `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` qua `PROC_THREAD_ATTRIBUTE_JOB_LIST` trước initial thread; không `Process.Start` rồi assign, không managed-only fallback.
- `CREATE_SUSPENDED | EXTENDED_STARTUPINFO_PRESENT | STARTF_USESTDHANDLES`; publish state trước `ResumeThread`; lỗi nào cũng giữ/kill Job, không untrack process sống.
- `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` chỉ gồm đúng 3 stdio child handles; Job handle không inherited; unrelated handles/secrets không lộ. Hỗ trợ outer Jobs tương thích nesting; outer không tương thích → launch error rõ, không fallback.
- Direct command/argument list, no shell. `CreateProcessW` applicationName + correctly quoted command line là native Windows process creation, không phải `cmd.exe`.
- Linux fail-fast khi thiếu `setsid`/`setpriv`, probe/launch lỗi hoặc thiếu `--pdeathsig`; báo cài `util-linux`, HTTP không bị ảnh hưởng, không unmanaged fallback. Linux vẫn best-effort, không claim descendant parity.
- Graceful manager order Automation → MCP và backstop 5 giây giữ nguyên. OS parent-death cleanup độc lập backstop; không dùng fixture cleanup làm host-death evidence.
- `Disposed`/factory untrack chỉ sau `TerminateJobObject` + process-handle exit xác nhận; kill/Wait failure không được biến thành cleanup success.
- Không C/C++ hoặc NuGet dependency mới; không đổi HTTP behavior, curated env, tool policy, redaction, skills hay scheduler.
- Tests dùng real root/children/grandchildren và real host `TerminateProcess`; assertions trước fixture cleanup. Linux runtime evidence chỉ bắt buộc khi có WSL; Windows tests là release gate.

## Review Focus

- Host chết trước `ResumeThread` hoặc trước publish → Job vẫn phải sở hữu và kill process (T011).
- Grandchildren/handle inheritance → stdio vẫn mở nhưng chỉ 3 child handles được inherit; host-death test dùng PID thật (T010/T011).
- Outer Job không tương thích → launch error rõ, không fallback unmanaged (T011).
- Cleanup kill/Wait exception hoặc timeout → không phát `Disposed`/untrack như thể đã an toàn (T012).
- `CreateProcessW` quoting với spaces/metacharacters → arguments tới đúng server, không shell expansion (T010).
- Linux thiếu tools/`--pdeathsig` → stdio fail-fast actionable, HTTP vẫn initialize/call `echo` (T013/T014).

---

### Task 10: Owned-process abstraction và Windows Job launcher

**Files:**
- Create: `CreatorFlow.Core/Mcp/Processes/{IOwnedProcess,OwnedProcessFactory,DotNetOwnedProcess,WindowsOwnedProcess,WindowsJobObject,WindowsProcessNative,WindowsCommandLine}.cs`
- Test: `CreatorFlow.Test/Mcp/{WindowsOwnedProcessTests,WindowsCommandLineTests}.cs`

**Interfaces:**
- `IOwnedProcess : IDisposable`: `Id`, `StandardInput`, `StandardOutput`, `StandardError` (`Stream`), `HasExited`, `WaitForExit(TimeSpan) → bool`, `KillTree()`.
- `OwnedProcessFactory.Create(StdioClientTransportOptions options) → IOwnedProcess`; Windows → `WindowsOwnedProcess.Start(options)`, non-Windows → `DotNetOwnedProcess` trong Task 013.
- `WindowsProcessNative`: định nghĩa `CreateJobObjectW`, `SetInformationJobObject`, `CreatePipe`, `InitializeProcThreadAttributeList`, `UpdateProcThreadAttribute`, `DeleteProcThreadAttributeList`, `CreateProcessW`, `ResumeThread`, `TerminateJobObject`, `WaitForSingleObject`, `CloseHandle` và structs cần thiết.
- Constants: `KILL_ON_JOB_CLOSE=0x2000`, `HANDLE_LIST=0x00020002`, `JOB_LIST=0x0002000D`, `CREATE_SUSPENDED=0x00000004`, `EXTENDED_STARTUPINFO_PRESENT=0x00080000`, `STARTF_USESTDHANDLES=0x00000100`.
- `WindowsCommandLine.BuildApplicationCommand(StdioClientTransportOptions)` giữ applicationName và quoting theo Microsoft C-runtime argument rules; không shell escaping.

- [ ] **Step 1 — RED:** smoke test launch real test server, đọc `process_id`/echo qua stdio, root tạo child rồi `KillTree` khiến cả hai exit; quoting cases spaces, quotes, backslashes và `&^><|` phải tới nguyên argument.
- [ ] **Step 2 — chạy focused tests trên Windows**, xác nhận FAIL do abstraction/native launcher chưa tồn có.
- [ ] **Step 3 — implement** safe handle ownership, Job/HandleList creation, stdio pipes, suspended CreateProcess + Resume, native waits/kill và command quoting. Không tích hợp transport ở task này.
- [ ] **Step 4 — focused GREEN + existing stdio contract tests**, xác nhận không có handle/process leak.
- [ ] **Step 5 — commit `feat(mcp): add Windows job owned process launcher`.**

### Task 11: Host-death, nested-job và handle-isolation acceptance

**Files:**
- Modify: `CreatorFlow.Core/Mcp/Processes/{WindowsOwnedProcess,WindowsJobObject,WindowsProcessNative}.cs`
- Modify: `CreatorFlow.McpTestServer/{Program.cs,CreatorFlow.McpTestServer.csproj}` để thêm `ownership-host` mode reference Core.
- Test: `CreatorFlow.Test/Mcp/{WindowsOwnedProcessTests,WindowsHostDeathTests}.cs`

**Interfaces:**
- `ownership-host` launch real MCP root/children, publish root/child PIDs qua stdout, rồi có thể bị test kill mà không chạy managed cleanup.
- Test helpers dùng real PIDs và outer compatible Job; không dùng fixture kill trước assertions.

- [ ] **Step 1 — RED:** host bị `TerminateProcess` trước publish, trước resume và trong lúc root đang fork; root/children/grandchildren phải exit mà không có managed Abort. Thêm outer-compatible nested-job case và outer-incompatible clear-error case.
- [ ] **Step 2 — RED handle matrix:** chỉ 3 stdio handles được inherit; unrelated secret pipe và Job handle không bị child giữ; stdio protocol vẫn hoạt động khi parent không drain stderr ngay.
- [ ] **Step 3 — implement minimal corrections** trong attribute-list lifetimes, handle cleanup, Resume/failure và Job ownership; không giải bằng timeout managed mới.
- [ ] **Step 4 — focused GREEN:** mọi PID exit trước fixture cleanup, outer-compatible nesting pass, incompatible nesting fail rõ, không Job/handle leak.
- [ ] **Step 5 — commit `test(mcp): prove Windows host death ownership`.**

### Task 12: DirectStdioClientTransport dùng IOwnedProcess và completion-safe cleanup

**Files:**
- Modify: `CreatorFlow.Core/Mcp/{DirectStdioClientTransport,SdkMcpClientSessionFactory,McpConnectionManager,McpShutdownCoordinator}.cs` chỉ phần cần thay raw Process/abort contract.
- Test: `CreatorFlow.Test/Mcp/{McpLifecycleTests,McpConnectionContractTests,McpShutdownCoordinatorTests}.cs`

**Interfaces:**
- Transport giữ `IOwnedProcess`, không `System.Diagnostics.Process`; `StandardInput/Output/Error` từ Task 010 đi thẳng vào `StreamClientTransport`.
- `KillTree` xong phải `WaitForExit` thành công trước `Disposed`; false/exception giữ ownership và cleanup completion faulted, không untrack như success.
- Graceful/repeated abort dùng cùng cleanup completion; process-exit vẫn bounded trong host, còn OS Job là final guarantee.

- [ ] **Step 1 — RED:** chạy lại direct start/publish, cancelled-factory, graceful-first, repeated-abort regressions trên Windows launcher; thêm kill/Wait failure injection chứng minh không `Disposed` giả.
- [ ] **Step 2 — implement integration tối thiểu**, thay raw Process calls bằng `IOwnedProcess`, giữ protocol/policy/health/redaction hiện hữu và cleanup completion semantics.
- [ ] **Step 3 — focused GREEN** toàn bộ lifecycle/connection/shutdown + F01 host-death regressions; không còn test nào chứng minh exit bằng fixture cleanup.
- [ ] **Step 4 — full DEFAULT suite**, xác nhận PASS và không có process/handle leak.
- [ ] **Step 5 — commit `fix(mcp): integrate OS owned stdio lifecycle`.**

### Task 13: Linux parent-death prerequisites và fail-fast

**Files:**
- Create: `CreatorFlow.Core/Mcp/Processes/{LinuxProcessLauncher,LinuxPrerequisitesException}.cs`
- Modify: `CreatorFlow.Core/Mcp/Processes/{OwnedProcessFactory,DotNetOwnedProcess}.cs`
- Test: `CreatorFlow.Test/Mcp/LinuxProcessLauncherTests.cs`

**Interfaces:**
- `LinuxProcessLauncher.CreateStartInfo(options) → ProcessStartInfo`: executable `setsid`, args `setpriv --pdeathsig SIGKILL -- <command> <args...>`; direct exec, no shell.
- Dedicated long-lived spawning thread cho Linux launches; `OwnedProcessFactory` fail-fast `LinuxPrerequisitesException` nếu thiếu tools/probe/launch support, message hướng dẫn cài `util-linux`.

- [ ] **Step 1 — RED:** fake probe thiếu `setsid`, thiếu `setpriv`, thiếu `--pdeathsig` và launch failure phải throw actionable error; HTTP factory không gọi Linux stdio probe. Command mapping giữ nguyên args/metacharacters.
- [ ] **Step 2 — implement** probe/launcher/dedicated thread/fail-fast; không fallback `Process.Start` unmanaged và không thay config schema.
- [ ] **Step 3 — focused GREEN + existing tests trên Windows không bị ảnh hưởng.** Nếu có WSL, chạy real parent-death direct-root + process-group best-effort test và ghi rõ descendants limitation.
- [ ] **Step 4 — commit `fix(mcp): fail fast unsupported Linux stdio`.**

### Task 14: Full verification, review và F01 convergence

**Files:**
- Modify: `specs/010-m5-3-mcp-client/{tasks.md,checklists/requirements.md}`, `docs/reviews/2026-12-07-m5-3-ocr-delegate-review.md`
- Evidence: `specs/010-m5-3-mcp-client/evidence/`

- [ ] **Step 1:** chạy focused F01 suites → full DEFAULT suite → npm → Windows/Linux builds tuần tự; không thread-limit flags.
- [ ] **Step 2:** chạy fresh real stdio/http acceptances và recursive secret scans; kiểm tra host-death Job evidence, không còn MCP process.
- [ ] **Step 3:** whole-branch OCR Delegate + focused Windows interop/security review (Job/HandleList, native handle lifetime, parent death, nested jobs, Linux fail-fast). Fix Critical/Important bằng regression và scoped re-review.
- [ ] **Step 4:** đóng T009/F01 trong tasks/review, ghi Linux limitation rõ, commit `docs(mcp): close process ownership review`; working tree sạch, chưa merge/push nếu user chưa chọn.

## Self-Review — F01 addendum

- **Coverage:** Windows native ownership → T010/T011; transport/cleanup → T012; Linux fail-fast → T013; acceptance/convergence → T014.
- **Type consistency:** mọi task dùng cùng `IOwnedProcess` streams/`WaitForExit`/`KillTree`; không truyền raw `Process` sang Task 012.
- **Review focus:** host death pre-resume, handle inheritance, nested compatibility, cleanup failure, quoting và Linux prerequisites đều có owning tests.
- **Proportion:** plan chỉ chốt boundaries, constants, signatures và proof commands; P/Invoke struct layouts/native launcher body thuộc implementer với official API docs, không phải design doc song song.
