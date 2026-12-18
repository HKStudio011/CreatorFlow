# M6.1B — Local Full-Trust Plugin System Design Spec

## Intent

Mở rộng seam của M6.1A thành plugin system local dùng thật: một plugin folder có thể đóng góp **file handlers, declarative canvas nodes và agent/external-MCP tools** qua `CreatorFlow.PluginSdk`, với live load/update/unload trong khi app đang chạy.

Plugin là **full-trust .NET code do người dùng cài trực tiếp**, không phải sandbox. Thiết kế bảo vệ host khỏi lỗi gói tin, xung đột registry, stale references và truy cập project trái phép; không tuyên bố cô lập được plugin độc hại sau khi người dùng đã đồng ý cài.

## User decisions

- Chọn phạm vi **full file handlers + nodes + tools**, không dừng ở file-handler plugins.
- **Enable all on install:** sau khi người dùng xác nhận cài, mọi capabilities được khai báo trong manifest đều enabled; không có plugin-tool opt-in riêng.
- **Live load/update/unload:** không yêu cầu restart để áp dụng thay đổi plugin.
- Giữ quyết định trước: plugin chỉ logic + schema, **không Razor UI riêng**; renderer là built-in.
- External MCP vẫn tuân authentication và project permissions hiện có. Enable-all không bypass `Read`/`Write`/agent permissions hoặc control-plane guards.
- Chỉ người dùng tương tác được install/update/disable/uninstall plugin. Agent, automation và MCP clients **không được quản trị plugin**.

## Current constraints từ codebase

- `FileHandlerRegistry(IEnumerable<IFileHandler>)` thay built-ins bằng custom sequence; loader phải compose built-ins + plugins, không làm mất built-ins.
- `CanvasNode.Type` là enum được persist. Plugin nodes cần một additive representation tương thích `canvas.json` hiện có.
- `CanvasNodeWidget` và `CanvasNodeModel` đang switch theo enum; cần built-in schema renderer và unavailable fallback.
- Agent tools đi qua `AgentTooling`, skill snapshots và `MergeTools`; external MCP host dùng static `ExternalMcpTools` trong một WebApplication riêng.
- External MCP đã có authenticated project authorization và generic list/call pattern cho external tools; plugin tools phải tái sử dụng pattern này thay vì rebuild listener khi catalog đổi.
- `WorkspaceFiles` là guarded filesystem seam hiện có. PluginSdk vẫn net10 thuần và không reference Core/UI/MAUI/ASP.NET.

## Approaches

### A — File-handler plugins only

Load assembly và ghép `IFileHandler` vào registry. Nhỏ nhưng không đáp ứng lựa chọn full nodes + tools.

### B — Full contributions qua một `PluginCatalog` (chọn)

Một module `PluginCatalog` quản lý manifest, collectible `AssemblyLoadContext`, immutable snapshots và active-operation leases. Các adapter đưa contributions vào file-handler registry, schema-node renderer, agent snapshots và external-MCP generic gateway.

Trade-off: cần nâng persistence cho plugin nodes và lifecycle phức tạp hơn; đổi lại chỉ có một nguồn trạng thái plugin, live unload nhất quán và không tạo registry/tool policy song song.

### C — Restart-scoped full plugins

Đơn giản hóa ALC và registry replacement nhưng bị loại vì user đã chọn live load/update/unload.

## Goals và non-goals

### Goals

- Cài plugin từ một local folder chứa `plugin.json` và managed entry assembly.
- Hiển thị manifest/capabilities và cảnh báo full-trust trước khi xác nhận.
- Load thành công là enable toàn bộ contributions đã khai báo; built-ins vẫn hoạt động.
- Live update/unload chặn operations mới, xử lý active calls bằng cooperative cancellation và giải phóng collectible context khi thật sự có thể.
- Plugin nodes round-trip trong `canvas.json`; thiếu plugin không làm mất dữ liệu hoặc chặn mở project.
- Agent và external MCP invoke cùng `IPluginTool` implementation, cùng validation/audit/lifecycle lease.
- Sample plugin thật chứng minh file handler + node + tool, bao gồm authenticated external-MCP acceptance.

### Non-goals / anti-goals

- Marketplace, remote download, auto-update, signing/trust store hoặc dependency resolver ngoài plugin folder.
- Sandbox, process isolation, permission tường trình cho từng tool, hoặc tuyên bố chặn được malicious full-trust code.
- Plugin Razor components, JavaScript UI, arbitrary HTML hoặc custom CSS.
- Agent/MCP-driven plugin install, enable, update hoặc uninstall.
- Automatic node-schema migration, binary/project format migration ngoài additive fields được mô tả.
- Force-unload non-cooperative code, kill app process, hoặc báo unloaded khi ALC còn references.
- Thay đổi media generation/timeline/provider semantics ngoài plugin adapters cần thiết.

## 1. Plugin package và trust confirmation

Mỗi package là một thư mục local:

```text
sample.cfnote/
  plugin.json
  Sample.CfNote.dll
  <plugin-managed dependencies>
```

Manifest tối thiểu:

```json
{
  "id": "sample.cfnote",
  "version": "1.0.0",
  "sdkVersion": 1,
  "entryAssembly": "Sample.CfNote.dll",
  "entryType": "Sample.CfNote.CfNotePlugin",
  "fileHandlers": ["cfnote"],
  "nodes": [
    {
      "id": "note",
      "schemaVersion": 1,
      "title": "Note",
      "fields": [
        { "id": "body", "type": "text", "title": "Body", "required": true }
      ]
    }
  ],
  "tools": [
    {
      "id": "create_note",
      "description": "Create a note asset and plugin node.",
      "readOnly": false,
      "inputSchema": { "type": "object" }
    }
  ]
}
```

Yêu cầu:

- `id`, contribution IDs và `version` có canonical format rõ ràng; so sánh ID là ordinal. Exposed tool name là `plugin__<pluginId>__<toolId>`; node type là `<pluginId>:<nodeId>`.
- `sdkVersion` major phải tương thích host. Entry type implement `ICreatorFlowPlugin` từ PluginSdk.
- Manifest khai báo đầy đủ handlers/tools mà entry point trả về. Contribution không khai báo hoặc khai báo nhưng thiếu implementation đều làm load fail.
- `entryAssembly`, dependencies và install layout phải nằm trong package/install root; reject traversal, absolute payload paths và reparse-point escapes.
- UI cài hiển thị ID, version, handlers, nodes, read/write tools và cảnh báo: **plugin là full-trust code, có thể thực thi quyền của app; chỉ cài nếu tin nguồn gốc**.
- Xác nhận cài là đồng ý enable tất cả capabilities. Không hiển thị toggle từng tool giả tạo cảm giác sandbox.
- Package được copy vào app-managed plugin root cạnh application settings bằng temp directory + atomic move. Source folder do user chọn không được coi là workspace path.

## 2. PluginSdk contracts

PluginSdk tiếp tục là net10-only, không reference Core/UI/MAUI/ASP.NET và không thêm UI dependency.

Giữ nguyên `IFileHandler` và `ITextFileReader`. Thêm một surface nhỏ theo hướng:

- `ICreatorFlowPlugin`: entry point trả file-handler và tool contributions; declarative node definitions đọc từ manifest.
- `IPluginTool`: stable local `Id` và `InvokeAsync(JsonElement input, IPluginToolContext context, CancellationToken ct)` trả structured JSON result.
- `IPluginToolContext`: chỉ expose guarded workspace và plugin-owned canvas operations cần cho logic + schema.
- `IPluginWorkspace`: mở rộng `ITextFileReader` với bounded read/write text và guarded directory creation cần cho sample/basic tools; mọi path vẫn qua `WorkspaceFiles` guards ở Core adapter.
- `IPluginCanvas`: create/update **plugin-owned nodes của chính plugin** bằng typed node ID + JSON properties. Không expose `CanvasDocument`, Core types hoặc quyền sửa built-in/other-plugin nodes.

Core adapters tạo `AIFunction`/MCP results từ JSON schema và contracts này. PluginSdk không reference `Microsoft.Extensions.AI` hoặc MCP SDK.

Đây là contract version 1; không thêm generic host `IServiceProvider`, arbitrary service locator hoặc Core assembly reference.

## 3. `PluginCatalog`: một nguồn trạng thái

`PluginCatalog` là module trung tâm và singleton ở mỗi host:

- Serialize install/load/update/unload mutations bằng một lifecycle gate.
- Publish immutable catalog snapshot chứa loaded handlers, node schemas và tool descriptors.
- Mọi consumer dùng snapshot/lease, không giữ trực tiếp `AssemblyLoadContext`.
- Mỗi preview/tool invocation giữ lease tới khi hoàn tất và truyền `CancellationToken` xuống plugin.
- Trạng thái tối thiểu: `Loading`, `Loaded`, `Draining`, `UnloadPending`, `Unloaded`, `Faulted`; runtime errors được sanitize và không ghi secrets/raw paths.
- Một plugin fault được cô lập khỏi plugin khác và built-ins; load mới chỉ publish sau khi toàn bộ manifest/contributions/conflict checks hợp lệ.
- Cài đặt enabled/disabled được persist atomically để restart không vô tình load lại plugin đã disable.

Registry composition:

1. Built-in image/video/audio/Markdown/text handlers giữ nguyên và có precedence ổn định.
2. Plugin handlers nằm sau built-ins và trước unsupported fallback.
3. Built-in extension là reserved; hai plugin không được claim cùng extension. Conflict làm mutation fail với `plugin_conflict`, không dùng load order ngầm.
4. `FileHandlerRegistry` expose snapshot-backed composition mà vẫn giữ `PreviewAsync`/path-guard ordering và public behavior hiện có.

## 4. Live load, update và unload

### Load/update

- Load tạo collectible `AssemblyLoadContext`; framework assemblies và `CreatorFlow.PluginSdk` dùng host context để contract identity thống nhất. Plugin-managed dependencies resolve từ chính package.
- Plugin entry assembly dùng được contracts từ PluginSdk nhưng không được inject Core/UI/McpServer services.
- Update cùng plugin ID là một lifecycle mutation: drain/remove old snapshot trước khi publish new version; không cho hai versions cùng phục vụ operations.
- Nếu update load fail, trạng thái `Faulted` và dữ liệu project vẫn mở được; không giả vờ version mới đang chạy. Các package files cũ không bị xóa ngoài confirmed cleanup.

### Unload/disable

1. Persist disabled state và chuyển plugin sang `Draining`.
2. Remove plugin khỏi published snapshot **ngay lập tức**: previews/tools mới trả `plugin_unavailable`; node renderer chuyển unavailable fallback.
3. Cancel active preview/tool leases bằng cooperative cancellation.
4. Khi leases/refs được giải phóng, dispose contributions theo contract, gọi `AssemblyLoadContext.Unload()` và chuyển `Unloaded`.
5. Nếu references chưa được giải phóng sau bounded observation, hiển thị `UnloadPending`; không block UI vô hạn và không claim collectible unload đã hoàn tất.
6. Disable là logical live unload ngay cả khi physical file deletion phải chờ. Uninstall chỉ xóa files sau confirmed unload; nếu OS còn lock, giữ disabled package và báo cleanup pending thay vì force delete.

Plugin tools/handlers phải tuân cancellation và không giữ host references sau return. Test acceptance dùng plugin thật cooperative. Một non-cooperative plugin có thể ở `UnloadPending`; đây là giới hạn full-trust rõ ràng, không phải PASS unload.

## 5. Declarative plugin nodes và persistence

Thay đổi additive, giữ tất cả built-in `CanvasNode.Type` values và `CanvasStore.AddNode` signature:

- Thêm `CanvasNodeType.Plugin` sentinel.
- `CanvasNodeData` thêm `PluginType` (`pluginId:nodeId`), `PluginSchemaVersion` và JSON `PluginProperties`.
- Node fields hỗ trợ tối thiểu `text`, `multiline`, `number`, `boolean`, `select` và `assetPath`; field schema có ID, title, required và options khi phù hợp.
- Built-in renderer tạo controls từ schema; không execute markup/Razor từ plugin.
- Canvas có built-in add-plugin-node flow từ catalog và plugin tool cũng có thể tạo node.
- Khi plugin/schema version không khả dụng, node hiển thị read-only unavailable placeholder chứa `PluginType`; giữ nguyên `PluginProperties`, position, edges và asset paths khi save.
- Unknown fields được giữ khi round-trip. Automatic schema migration là non-goal; incompatible version trở thành read-only thay vì ghi đè dữ liệu.

## 6. Agent tool integration

Một `PluginToolGateway`/adapter trong Core dùng catalog snapshot để:

- Validate arguments bằng manifest JSON Schema trước khi invoke.
- Tạo `AIFunction` có exposed name/description/schema và invoke `IPluginTool` với current project context, cancellation và lease.
- Append toàn bộ loaded plugin tools vào interactive/delegation/automation/external-agent snapshots theo quyết định enable-all; không thêm per-skill plugin opt-in.
- Giữ built-in và external-MCP behavior hiện có. Duplicate exposed names fail closed qua `MergeTools`; không replace built-in/MCP tool.
- External agent/automation vẫn cần project permissions và run leases hiện có.
- Plugin exception trả sanitized `plugin_tool_failed`; results được size-cap và redaction như tool outputs hiện có. Không trả raw exception/stack trace/install paths cho LLM/MCP clients.

Unload loại tool khỏi snapshots mới ngay; run snapshot cũ vẫn phải acquire lease khi invoke và nhận `plugin_unavailable` nếu plugin đã draining.

## 7. External MCP integration

Không rebuild `McpServerHost` khi catalog thay đổi. Thêm hai built-in static tools vào `ExternalMcpTools`:

- `list_plugin_tools(projectName)` — trả descriptors của loaded plugin tools cho project đã authorize.
- `call_plugin_tool(projectName, toolName, arguments)` — validate exposed name/schema và invoke qua cùng Core adapter.

Policy:

- Authentication và audit hiện có bắt buộc.
- `readOnly=true` yêu cầu project `Read`; mutating tool yêu cầu `Write`. External agent tasks vẫn yêu cầu category permission tương ứng.
- Không thêm per-plugin MCP opt-in vì user chọn enable-all; không có `ExternalMcp` permission mới trong milestone này.
- List/call dùng catalog tại thời điểm request nên live unload được phản ánh mà không restart/rebind listener.
- Không expose plugin management qua MCP.

Acceptance phải gọi authenticated loopback MCP thật: list thấy sample tool, call tạo file/node, unload rồi list không còn tool và call cũ trả `plugin_unavailable`.

## 8. Errors, conflicts và resource limits

Stable sanitized codes tối thiểu:

- `plugin_manifest_invalid`
- `plugin_sdk_incompatible`
- `plugin_load_failed`
- `plugin_conflict`
- `plugin_unavailable`
- `plugin_unload_pending`
- `plugin_tool_failed`
- `project_not_allowed`

Manifest, schemas, tool input/output và log messages có bounded sizes để tránh memory/log abuse; limits được ghi trong implementation plan và tests. Fault của một plugin không được xóa built-ins, làm mất node data hoặc mở quyền project mới.

## 9. Sample plugin và functional acceptance

Tạo `CreatorFlow.SamplePlugin` chỉ reference PluginSdk:

- `.cfnote` text handler tạo preview bounded bằng `ITextFileReader`.
- `sample.cfnote:note` schema node với body text và optional asset path.
- `plugin__sample.cfnote__create_note` tool validate input, ghi `assets/<safe-name>.cfnote` qua `IPluginWorkspace`, tạo plugin node qua `IPluginCanvas` và trả IDs/paths dạng JSON.
- Một cooperative slow tool dùng cho live-unload cancellation/lease tests; không dùng tool này trong UI demo thông thường.

Acceptance matrix:

| Hạng mục | PASS yêu cầu |
|---|---|
| Package validation | Bad manifest/SDK/path/reparse/duplicate contribution bị reject sanitized; host và built-ins vẫn dùng được |
| Install + enable-all | User xác nhận một lần; handler/node/tool đều khả dụng, không có hidden undeclared contribution |
| File handlers | `.cfnote` preview thật qua Assets/Canvas; built-in preview và unsupported fallback không regression |
| Nodes | Add/edit/save/reload plugin node; unload giữ raw data và unavailable fallback; reload khôi phục renderer |
| Agent tools | Real schema/invoke path tạo file + node; duplicate name, invalid args, cancellation và stale snapshot được test |
| External MCP | Authenticated list/call thật; project `Read`/`Write` enforcement; live catalog changes không cần listener restart |
| Live lifecycle | Update đổi snapshot; unload chặn calls mới, cancel cooperative call, giải phóng collectible context; non-cooperative case là `UnloadPending` |
| Regression | Full old+new tests, npm, sequential Windows/Linux builds 0 errors; independent Spec + Security reviews clean |

## 10. Evidence và convergence

- Unit/integration tests dùng real sample DLL được build, không mock assembly loader cho acceptance chính.
- Real workspace evidence cho `.cfnote`, `canvas.json` trước/sau unload/reload và sanitized plugin status.
- Real authenticated loopback MCP evidence, redact tokens/absolute user paths/secrets.
- Full DEFAULT không dùng thread-limit flags; npm → Windows → Linux tuần tự.
- Security review tập trung install trust boundary, path/reparse guards, ALC dependency resolution, stale leases/snapshots, tool authorization, redaction và unload honesty.
- Không merge/push cho tới khi user chọn sau convergence.
