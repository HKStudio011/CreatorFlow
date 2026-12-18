# M6.1B Local Full-Trust Plugin System Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Cài và chạy live các local full-trust plugins có file handlers, declarative canvas nodes và agent/external-MCP tools qua một `PluginCatalog` dùng chung.

**Architecture:** PluginSdk chỉ chứa contracts net10. Core chứa manifest loader, collectible ALC catalog với immutable snapshots/leases, guarded adapters và package store; UI/McpServer là composition roots. External MCP dùng generic list/call tools nên live catalog không rebuild listener.

**Tech Stack:** .NET 10/C#, collectible `AssemblyLoadContext`, `System.Text.Json`, `JsonSchema.Net 9.7.3` (Core only), Microsoft.Extensions.AI, Blazor/bUnit, xunit v3/MTP.

**Spec:** [spec.md](./spec.md) — design đã được user approve 2026-12-17.

## Global Constraints

- PluginSdk net10-only, không reference Core/UI/MAUI/ASP.NET, Microsoft.Extensions.AI, MCP SDK hoặc `JsonSchema.Net`; dependency direction vẫn một chiều.
- `ICreatorFlowPlugin`, `IPluginTool`, context contracts và sample plugin chỉ dùng PluginSdk; plugin là full-trust code và install confirmation là trust decision duy nhất.
- Enable-all áp dụng cho declared contributions của loaded plugin. Global MCP `EnabledTools`, authentication, project `Read`/`Write` và agent category permissions vẫn bắt buộc.
- Tool names: `plugin__<pluginId>__<toolId>`; node types: `<pluginId>:<nodeId>`. Built-in extensions reserved; plugin extension/tool conflicts fail closed.
- Manifest/input/result text giới hạn **65,536 UTF-8 bytes**; serialized input schema **32,768 bytes**; MCP list tối đa **100 tools**; plugin workspace text read/write **65,536 bytes**.
- Production unload observation **10 giây**; timeout là `UnloadPending`, không phải unloaded. New calls bị chặn ngay khi draining.
- `CanvasStore.AddNode` và built-in node values không đổi; plugin persistence chỉ additive.
- Full old+new tests, npm và sequential Windows/Linux builds 0 errors; không merge/push nếu user chưa chọn.

## Review Focus

- **Pre-consent inspection:** đọc manifest không được load entry assembly hoặc chạy static initializer — `PackageStore_Inspect_DoesNotLoadAssembly` (T007).
- **Stale agent snapshot sau unload:** tool được snapshot trước unload nhưng invoke sau unload phải trả `plugin_unavailable` khi reacquire lease — `PluginToolGateway_StaleSnapshot_UnloadBlocksInvocation` (T005).
- **Missing/incompatible schema:** save/reload phải giữ unknown `PluginProperties`, edges và positions — `CanvasStore_MissingPlugin_RoundTripsRawNodeWithoutDataLoss` (T004).
- **Read/write TOCTOU:** descriptor được lease tại invocation quyết định quyền; read-only project không thể gọi mutating tool sau update — `CallPluginTool_MutatingAfterUpdate_RequiresWrite` (T006).
- **Failed mutation:** bad update/conflict không được publish nửa snapshot hoặc xóa built-ins — `PluginCatalog_FailedUpdate_KeepsConsistentSnapshot` (T002/T003).

---

### Task 1: PluginSdk contracts và manifest loader

**Files:**
- Create: `CreatorFlow.PluginSdk/{ICreatorFlowPlugin,PluginContributions,IPluginTool,IPluginToolContext,IPluginWorkspace,IPluginCanvas}.cs`
- Create: `CreatorFlow.Core/Plugins/{PluginManifest,PluginNodeDefinition,PluginToolDefinition,PluginFieldDefinition,PluginManifestLoader}.cs`
- Modify: `CreatorFlow.Core/CreatorFlow.Core.csproj` (`JsonSchema.Net 9.7.3`, Core only)
- Test: `CreatorFlow.Test/Plugins/PluginManifestLoaderTests.cs`

**Interfaces:**
- Produces: `ICreatorFlowPlugin.CreateContributions()` → `PluginContributions(IReadOnlyList<IFileHandler>, IReadOnlyList<IPluginTool>)`.
- `IPluginTool.Id`; `Task<JsonElement> InvokeAsync(JsonElement input, IPluginToolContext context, CancellationToken ct)`.
- `IPluginWorkspace : ITextFileReader` thêm fixed-limit `ReadTextAsync`/`WriteTextAsync` và guarded `CreateDirectoryAsync`; `IPluginCanvas` chỉ create/update plugin-owned nodes bằng `JsonObject`.
- `PluginManifestLoader.ReadAsync(string packageDirectory, CancellationToken ct)` đọc bounded `plugin.json`, parse và validate mà không load assembly.

- [ ] **Step 1 — RED:** tests cho manifest hợp lệ, JSON rỗng/quá 65.536 bytes, SDK khác `1`, IDs không canonical, duplicate handler/node/tool IDs, schema quá 32.768 bytes, entry path absolute/traversal/reparse escape; thêm fake contract implementation để biên dịch đúng public surface.
- [ ] **Step 2 — run RED:** `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj --filter "FullyQualifiedName~PluginManifestLoaderTests"`; FAIL vì types chưa tồn tại.
- [ ] **Step 3 — implement:** contracts có XML docs; manifest records và loader dùng filesystem metadata/System.Text.Json + `JsonSchema.Net` để validate schema syntax ngay khi load, chưa có ALC hoặc plugin execution.
- [ ] **Step 4 — GREEN:** chạy lại filter; tất cả invalid cases trả sanitized `plugin_manifest_invalid` hoặc `plugin_sdk_incompatible`, không raw absolute paths.
- [ ] **Step 5 — commit:** `feat(plugins): add sdk contracts and manifest loader`.

### Task 2: Real sample plugin và collectible `PluginCatalog`

**Files:**
- Create: `CreatorFlow.SamplePlugin/CreatorFlow.SamplePlugin.csproj`, `CreatorFlow.SamplePlugin/plugin.json`
- Create: `CreatorFlow.SamplePlugin/{CfNotePlugin,CfNoteFileHandler,CreateNoteTool,SlowNoteTool}.cs`
- Create: `CreatorFlow.Core/Plugins/{PluginCatalog,PluginSnapshot,PluginDescriptor,PluginToolDescriptor,PluginLoadContext,PluginOperationLease,PluginStatus}.cs`
- Modify: `CreatorFlow.slnx`, `CreatorFlow.Test/CreatorFlow.Test.csproj` (build/copy sample output, không compile-reference sample types)
- Test: `CreatorFlow.Test/Plugins/PluginCatalogTests.cs`

**Interfaces:**
- Consumes: T001 manifest/contracts.
- Produces: `PluginCatalog.Current`, `Changed`, `LoadAsync(packageDirectory, ct)`, `UnloadAsync(pluginId, ct)` và internal lease acquisition cho handlers/tools.
- `PluginSnapshot` expose read-only handlers/node schemas/tool descriptors/statuses; `UnloadAsync` trả `Unloaded` hoặc `UnloadPending`.
- Sample package khai báo `.cfnote`, `sample.cfnote:note`, `plugin__sample.cfnote__create_note` và cooperative slow tool.

- [ ] **Step 1 — RED:** real-DLL tests cho load/publish, undeclared contribution, SDK identity, duplicate extension/tool, dependency resolution, failed update không publish nửa snapshot, held lease → pending, release lease → collectible unload.
- [ ] **Step 2 — run RED:** `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj --filter "FullyQualifiedName~PluginCatalogTests"`; FAIL vì catalog/sample chưa có.
- [ ] **Step 3 — implement:** sample chỉ reference PluginSdk; catalog serialize mutations, publish immutable snapshots, share framework/PluginSdk với default ALC, cancel/drain leases và gọi collectible `Unload()`. Tests dùng short observation timeout và condition-based GC checks, không sleep cố định.
- [ ] **Step 4 — GREEN:** chạy filter; new calls sau drain fail `plugin_unavailable`, non-cooperative held lease là `UnloadPending`, lỗi một plugin không ảnh hưởng snapshot khác.
- [ ] **Step 5 — commit:** `feat(plugins): add collectible plugin catalog`.

### Task 3: Live file-handler composition

**Files:**
- Modify: `CreatorFlow.Core/FileHandlers/FileHandlerRegistry.cs`
- Modify: `CreatorFlow.App/MauiProgram.cs`, `CreatorFlow.App.Linux/MauiProgram.cs`
- Test: `CreatorFlow.Test/FileHandlers/FileHandlerRegistryTests.cs`, `CreatorFlow.Test/Plugins/PluginCatalogTests.cs`

**Interfaces:**
- Consumes: `PluginCatalog.Current` và handler leases từ T002.
- Produces: `FileHandlerRegistry(PluginCatalog plugins)`; constructor `IEnumerable<IFileHandler>?` cũ giữ nguyên behavior cho callers/tests.

- [ ] **Step 1 — RED:** `.cfnote` trước load là unsupported, sau load preview text bounded, sau unload lại unsupported; `.png` luôn là image. Tests cho built-in reserved extension, hai plugin cùng extension và unload trong active preview.
- [ ] **Step 2 — run RED:** `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj --filter "FullyQualifiedName~FileHandlerRegistryTests|FullyQualifiedName~PluginCatalogTests"`.
- [ ] **Step 3 — implement:** catalog-backed registry đọc current snapshot mỗi operation, giữ `WorkspacePaths.ResolveWithinNoReparsePoints` trước selection và acquire/release lease quanh preview. DI dùng cùng catalog singleton ở cả heads.
- [ ] **Step 4 — GREEN:** filter PASS; custom-constructor legacy tests và toàn bộ M6.1A handler tests vẫn PASS.
- [ ] **Step 5 — commit:** `feat(plugins): compose live file handlers`.

### Task 4: Plugin node persistence, schema renderer và canvas adapter

**Files:**
- Modify: `CreatorFlow.PluginSdk/CanvasNodeType.cs`, `CreatorFlow.Core/Canvas/{CanvasNodeData,CanvasStore}.cs`
- Create: `CreatorFlow.Core/Plugins/PluginCanvasAdapter.cs`
- Modify: `CreatorFlow.UI/Components/Pages/Canvas.razor`, `CreatorFlow.UI/Components/Canvas/CanvasNodeModel.cs`, `CreatorFlow.UI/Components/Canvas/CanvasNodeWidget.razor`
- Create: `CreatorFlow.UI/Components/Canvas/PluginNodeFields.razor`
- Test: `CreatorFlow.Test/Plugins/{PluginNodePersistenceTests,PluginNodeRenderingTests}.cs`

**Interfaces:**
- Produces: `CanvasNodeType.Plugin`; `PluginType`, `PluginSchemaVersion`, `JsonObject PluginProperties` trên `CanvasNodeData`.
- `CanvasStore.AddPluginNode(document, pluginType, schemaVersion, x, y)`; `PluginCanvasAdapter : IPluginCanvas` enforce ownership/schema hiện tại.
- UI consumes `PluginCatalog.Current` schemas và `Changed`; built-in `AddNode` signature không đổi.

- [ ] **Step 1 — RED:** tests round-trip mọi field types, unknown properties/missing plugin/schema mismatch giữ raw data và edges; renderer add/edit/reload/unload fallback; adapter cấm sửa built-in/other-plugin nodes.
- [ ] **Step 2 — run RED:** `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj --filter "FullyQualifiedName~PluginNode"`.
- [ ] **Step 3 — implement:** additive model + `AddPluginNode`; built-in controls cho `text`, `multiline`, `number`, `boolean`, `select`, `assetPath`; catalog change refresh diagram bằng generation hiện có, không execute markup từ plugin.
- [ ] **Step 4 — GREEN:** filter + `FullyQualifiedName~CanvasPageRenderingTests` PASS; unavailable node save không drop properties.
- [ ] **Step 5 — commit:** `feat(plugins): add declarative canvas nodes`.

### Task 5: Guarded workspace và agent tools

**Files:**
- Create: `CreatorFlow.Core/Plugins/{PluginWorkspaceAdapter,PluginToolGateway}.cs`
- Modify: `CreatorFlow.Core/Agents/{AgentTooling,AgentDelegationService}.cs`, `CreatorFlow.Core/Automations/AutomationManager.cs`, `CreatorFlow.Core/ExternalMcp/ExternalAgentService.cs`, `CreatorFlow.UI/Components/Canvas/AgentChat.razor`
- Test: `CreatorFlow.Test/Plugins/{PluginWorkspaceAdapterTests,PluginToolGatewayTests}.cs`, `CreatorFlow.Test/AgentToolingTests.cs`

**Interfaces:**
- Produces: `PluginToolGateway.CreateTools(files, store, document)` → `List<AITool>` và `InvokeAsync(files, store, document, exposedName, arguments, writeAllowed, ct)` → bounded JSON string cho T006.
- Invocation acquires current lease, validates `JsonSchema.Net`, enforces readOnly/writeAllowed và saves canvas sau successful mutating call.

- [ ] **Step 1 — RED:** sample `create_note` tạo bounded asset + node; tests traversal/reparse/oversize, invalid args, undeclared tool, exception redaction/cap, duplicate name fail closed, stale snapshot sau unload, cancellation và readOnly ownership.
- [ ] **Step 2 — run RED:** `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj --filter "FullyQualifiedName~PluginToolGatewayTests|FullyQualifiedName~PluginWorkspaceAdapterTests"`.
- [ ] **Step 3 — implement:** adapters và gateway; append plugin tools sau built-ins nhưng vẫn merge với MCP qua `AgentTooling.MergeTools`. Thread gateway qua interactive/delegation/automation/external-agent composition paths; plugin tools không cần skill allowlist.
- [ ] **Step 4 — GREEN:** filters + `AgentToolingTests` + `AgentDelegationServiceTests` + `AutomationManagerTests` + `ExternalAgentServiceTests` PASS.
- [ ] **Step 5 — commit:** `feat(plugins): expose tools to agents`.

### Task 6: External MCP generic list/call

**Files:**
- Create: `CreatorFlow.Core/Plugins/ExternalPluginToolService.cs`
- Modify: `CreatorFlow.McpServer/{ExternalMcpTools,McpServerHost}.cs`
- Test: `CreatorFlow.Test/Plugins/ExternalPluginToolServiceTests.cs`, `CreatorFlow.Test/ExternalMcp/{McpReadToolsTests,McpWriteToolsTests}.cs`

**Interfaces:**
- Consumes: `PluginToolGateway.InvokeAsync` và descriptors từ T005.
- Produces: static MCP tools `list_plugin_tools(projectName)` và `call_plugin_tool(projectName, toolName, JsonElement arguments)`; không plugin-management MCP tools.

- [ ] **Step 1 — RED:** list cap 100/schema; authenticated project Read cho read-only, Write cho mutating; global `EnabledTools` vẫn áp dụng; denied project không có oracle; update readOnly→mutating vẫn chặn; unload ảnh hưởng list/call mà không restart listener.
- [ ] **Step 2 — run RED:** `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj --filter "FullyQualifiedName~ExternalPluginToolServiceTests"`.
- [ ] **Step 3 — implement:** `ExecuteAsync` giữ auth/audit/redaction; descriptor + lease tại invocation quyết định `writeAllowed`, tránh TOCTOU. Inject cùng gateway vào child WebApplication services, không rebind khi catalog đổi.
- [ ] **Step 4 — GREEN:** focused + MCP read/write suites PASS; audit chứa exposed tool name và sanitized result/error.
- [ ] **Step 5 — commit:** `feat(plugins): expose tools through external mcp`.

### Task 7: App-managed package store và persisted settings

**Files:**
- Create: `CreatorFlow.Core/Plugins/{PluginInstallState,PluginPackageStore,PluginInspection}.cs`
- Modify: `CreatorFlow.Core/Workspace/AppSettings.cs`
- Test: `CreatorFlow.Test/Plugins/PluginPackageStoreTests.cs`

**Interfaces:**
- Produces: `InspectAsync(sourceDirectory)` (không execute code), `InstallOrUpdateAsync`, `DisableAsync`, `UninstallAsync`, `LoadInstalledAsync`.
- `AppSettings.Plugins` lưu ID/version/install-relative path/enabled; runtime status không serialize secrets/raw source paths.

- [ ] **Step 1 — RED:** inspect hợp lệ không load static initializer; install enable-all, atomic copy, traversal/reparse rejection, update fault, disabled restart không load, uninstall chờ confirmed unload/cleanup pending.
- [ ] **Step 2 — run RED:** `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj --filter "FullyQualifiedName~PluginPackageStoreTests"`.
- [ ] **Step 3 — implement:** app-managed root cạnh `settings.json`, temp copy + atomic move, settings save trước disable, gọi catalog cho mutations và fault-isolated startup load. Chỉ interactive UI callers được quyền gọi management service.
- [ ] **Step 4 — GREEN:** filter PASS; inspect không tạo ALC, unload timeout không xóa locked package hoặc báo success giả.
- [ ] **Step 5 — commit:** `feat(plugins): manage local plugin packages`.

### Task 8: Built-in settings UI và host lifecycle wiring

**Files:**
- Modify: `CreatorFlow.UI/Components/Pages/{Settings,Assets,Canvas}.razor`
- Modify: `CreatorFlow.App/MauiProgram.cs`, `CreatorFlow.App.Linux/MauiProgram.cs`, `CreatorFlow.McpServer/McpServerHost.cs`
- Test: `CreatorFlow.Test/Plugins/{SettingsPluginRenderingTests,PluginHostRegistrationTests}.cs`

**Interfaces:**
- Consumes: catalog/package store/gateway từ T002–T007.
- Produces: cùng singleton graph ở Windows/Linux; startup load trước automation/MCP, catalog-driven refresh, UI inspect → full-trust confirmation → install/update/disable/uninstall.

- [ ] **Step 1 — RED:** bUnit tests hiển thị capabilities/cảnh báo, confirmation mới install, status/error sanitized, catalog change refresh Assets/Canvas; ServiceCollection smoke chứng minh built-ins + catalog + gateway cùng singleton.
- [ ] **Step 2 — run RED:** `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj --filter "FullyQualifiedName~SettingsPluginRenderingTests|FullyQualifiedName~PluginHostRegistrationTests"`.
- [ ] **Step 3 — implement:** Settings plugin section và DI wiring cả heads; `LoadInstalledAsync` trước automation/MCP start, shutdown theo thứ tự MCP/automation → catalog. Không thêm native folder-picker dependency; dùng local path input và package store inspection.
- [ ] **Step 4 — GREEN:** focused UI/DI + Assets/Canvas suites PASS; `npm run build`, Windows và Linux builds 0 errors.
- [ ] **Step 5 — commit:** `feat(plugins): add live plugin management ui`.

### Task 9: Real acceptance, security review và convergence

**Files:**
- Create: `CreatorFlow.Test/Plugins/PluginSystemAcceptanceTests.cs`, `specs/014-m6-1b-plugin-system/evidence/sample-plugin-results.json`
- Modify: `specs/014-m6-1b-plugin-system/{tasks.md,checklists/requirements.md}`
- Create: `docs/reviews/2026-12-17-m6-1b-plugin-system-review.md`

**Interfaces:**
- Consumes toàn bộ T001–T008; không production interface mới.

- [ ] **Step 1 — acceptance:** real sample install/load → `.cfnote` preview → node round-trip → agent invoke → authenticated loopback MCP list/call → live update/unload/reload. Lưu sanitized JSON evidence; non-cooperative pending không được ghi PASS unloaded.
- [ ] **Step 2 — focused/full:** chạy toàn bộ `FullyQualifiedName~Plugin` + `FullyQualifiedName~FileHandler`, sau đó `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj` DEFAULT. Flake phải isolated-pass + full rerun, không sửa tests để che lỗi.
- [ ] **Step 3 — builds:** `npm run build` trong `CreatorFlow.UI/vite-project`, rồi Windows `dotnet build CreatorFlow.App/CreatorFlow.App.csproj -f net10.0-windows10.0.19041.0` và Linux `dotnet build CreatorFlow.App.Linux/CreatorFlow.App.Linux.csproj` tuần tự, 0 errors.
- [ ] **Step 4 — independent reviews/fix loop:** Spec + Security diff review về pre-consent execution, ALC identity, path/reparse, stale leases, MCP authorization, redaction, unload honesty; fix mọi Critical/Important bằng regression và scoped re-review.
- [ ] **Step 5 — convergence/commit:** ghi counts, logs/evidence, limitations và tasks `[x]`; commit `docs(plugins): complete local plugin system review`. Không merge/push cho tới khi user chọn.
