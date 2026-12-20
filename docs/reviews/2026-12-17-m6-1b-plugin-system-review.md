# M6.1B — Final spec/security review và convergence

- **Branch:** `014-m6-1b-plugin-system`
- **Merge base:** `706492321f42a5363bd1f21b2fa9f7358d5db9d1`
- **Code được review cuối:** `4e65d7f487b580fbd270da6e6976a2435f5e65b9`
- **Phạm vi:** PluginSdk/local full-trust plugin loader, file handlers, declarative nodes, agent/external-MCP tools, Settings management UI và host lifecycle.
- **Quyết định convergence:** **APPROVED**. T001–T009 hoàn thành; independent Spec review **Spec clean**; Security review có 2 finding đã được fix và scoped re-review xác nhận `ADDRESSED`, không có new Critical/Important breakage.
- **Evidence chính:** `specs/014-m6-1b-plugin-system/evidence/sample-plugin-results.json`, verification/final-fix reports trong `.superpowers/sdd/plan-014-m6-1b-plugin-system/`.

## 1. T001–T009

| Task | Kết quả convergence |
|---|---|
| **T001 — SDK/manifest** | PluginSdk giữ net10-only; bounded manifest và JSON Schema validation trong Core; inspection không load/execute assembly. |
| **T002 — Catalog** | Collectible ALC, immutable snapshots, leases, live update/unload và honest `UnloadPending`; faulted-load cleanup cũng được weak observation. |
| **T003 — Handlers** | Built-ins → plugin handlers → unsupported; path guards trước selection; plugin preview giữ lease toàn bộ operation. |
| **T004 — Nodes** | Additive plugin node fields/schema renderer; unavailable fallback giữ dữ liệu; không execute plugin markup. |
| **T005 — Agent tools** | Guarded workspace/canvas context, schema validation, bounded/redacted results và shared gateway trên mọi agent composition path. |
| **T006 — External MCP** | Generic `list_plugin_tools`/`call_plugin_tool`; authentication, global EnabledTools, project Read/Write, audit/redaction và live catalog không rebind listener. |
| **T007 — Packages** | App-managed install/update/disable/uninstall; destination ancestor reparse validation; persisted state safe với null/ambiguous duplicates. |
| **T008 — UI/lifecycle** | Settings inspect → full-trust confirmation → enable-all; shared Windows/Linux singleton graph; production process-exit dùng một lifecycle handler. |
| **T009 — Verification/convergence** | Real sample acceptance, final security wave, full DEFAULT, npm, sequential builds, independent reviews và docs hoàn tất. |

## 2. Blocker và security findings đã đóng

### STJ rooting collectible ALC

Parameterless `JsonSerializer` serialization của anonymous type thuộc plugin assembly đã root `Type → Assembly → AssemblyLoadContext`; load-only control collect được, còn real tool invocation giữ ALC sống. Sample dùng `JsonObject` và có regression thật `invoke → lease release → Unloaded → update`. Third-party plugins phải tránh parameterless STJ overload trên plugin-owned types; dùng `JsonObject`/host-owned data và kiểm chứng collectible unload thật.

### External plugin workspace policy

External `call_plugin_tool` và external agent runs giờ bật explicit external-restrictions; mọi plugin `WriteTextAsync`/`CreateDirectoryAsync` đi qua `ExternalWorkspaceFilePolicy`. Control records như `canvas.json`, `timeline.json` và các thư mục automation/skills/agents/media/MCP không còn thể hiện qua generic plugin writes. Built-in/interactive/sample `assets/...` behavior không đổi.

### External canvas mutation lease

`ExternalPluginToolService.CallAsync` giữ shared `AutomationManager.AcquireAgentRunLockAsync` xuyên qua load → invoke → canvas save, ngăn race với interactive/automation agent runs. Cancellation/disposal không leak lease hoặc save sau failure.

Security scoped re-review verdict: **Both findings addressed, no new Critical/Important breakage**.

## 3. Verification cuối

| Gate | Kết quả |
|---|---|
| Real sample lifecycle | **1/1 PASS**: install/load, `.cfnote` preview, agent tool, authenticated MCP list/call, live update, stale call, unavailable node save/reload and reload. |
| Final security focused suites | **429/429 PASS**. |
| `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj --no-build` | **1069/1069 PASS**, 0 failed/skipped trên HEAD cuối. |
| Full DEFAULT first run | 1068/1069; Windows executable cleanup lock. Controller isolated first retry failed then retry passed 1/1, followed by full rerun 1069/1069. |
| `npm --prefix CreatorFlow.UI/vite-project run build` | **PASS** trên HEAD cuối. |
| Windows app build | **PASS**, 0 warnings, 0 errors. |
| Linux app build | **PASS tuần tự sau Windows**, 0 warnings, 0 errors. |
| Independent Spec review | **Spec clean**, no merge-blocking finding. |
| Independent Security review | 2 findings → fixed and re-reviewed **clean**. |
| Test/MCP process cleanup | Không còn owned test/McpTestServer/acceptance process. |

## 4. Interpretations và deferred minor triage

- **Delegation read-only:** delegated children chỉ nhận read-only plugin tools, giữ existing read-only child-agent contract. Enable-all không phải permission escalation; interactive/automation/external-agent mutating paths vẫn qua permissions và workspace policy tương ứng.
- **T5 partial persistence:** mutating plugin tool có thể ghi asset trước khi lỗi/oversize xảy ra tại canvas save. Host không có transaction chung workspace+canvas; failure được sanitize và node không được save khi invocation throw. Limitation được chấp nhận, không có rollback abstraction trong scope hiện tại.
- **T4 select clear:** optional select từng ghi `""` thay vì remove property; adapter fail-closed với `plugin_properties_invalid` và giữ dữ liệu, không phải silent corruption.
- **Test-quality minors còn lại:** early-return source-junction helper, cancellation/stale-acquire/dispatcher/timeout fidelity và refresh assertions được final Spec review triage là không chặn merge; tiếp tục theo dõi khi sửa các suite đó.

## 5. Limitations còn lại

- Không có desktop/WSLg visual E2E hoặc production `AppDomain` process-exit E2E; hai heads được compile/build và lifecycle composition/order tests kiểm chứng.
- Plugin là full-trust code, không sandbox; người dùng chỉ cài plugin tin được từ local folder.
- Non-compliant third-party plugin có thể tự root ALC (ví dụ parameterless STJ trên plugin-owned types) và trung thực ở `UnloadPending`.
- `call_plugin_tool` hiện chờ agent-run lease theo request cancellation, chưa có independent 60s timeout như external MCP client tool; availability coupling này là low/out-of-scope và được ghi nhận, không được tuyên bố đã fix.
- Reparse acceptance chính chạy Windows junction; Linux vẫn cần runtime validation trong môi trường WSLg.
- Windows MCP executable cleanup flake vẫn có thể tái hiện dưới tải; final run đã được isolated verify và full rerun xanh, nhưng root cause test-cleanup chưa được sửa trong M6.1B.
- Không merge/push trong convergence commit; người dùng quyết định bước tích hợp tiếp theo.
