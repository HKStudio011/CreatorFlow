# Run Notes — M1 Infinite Canvas (evidence, không screenshot)

**Ngày:** 2026-12-02 | **Branch:** `004-m1-infinite-canvas`

## Kiểm chứng tự động

| Việc | Kết quả |
|---|---|
| `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj` | **54/54 pass** (47 cũ + 7 canvas) — `test-results.txt` |
| `dotnet build CreatorFlow.UI` | 0 error / 0 warning |
| `dotnet build CreatorFlow.App -f net10.0-windows10.0.19041.0` | 0 error / 0 warning |
| `dotnet build CreatorFlow.App.Linux` | 0 error / 0 warning |
| `npm run build` (vite) | thành công |

## Acceptance map

| AC | Bằng chứng |
|---|---|
| US3.1 lưu đủ nodes/edges/positions/data (camelCase) | `SaveLoad_RoundtripsNodesEdgesPositionsContent` |
| US3.2 mở lại project đúng trạng thái | `Load_MissingFile_ReturnsEmptyDocument` + roundtrip |
| US3.3 canvas.json hỏng → báo lỗi + tạo mới | `Load_BrokenJson_ThrowsJsonException` |
| US1.2 nối edge đúng source/target | `AddEdge` + roundtrip edge |
| US1.3 vị trí node giữ khi lưu | roundtrip X/Y |
| Edge case xóa node kèm edge | `RemoveNode_AlsoRemovesConnectedEdges` |
| Asset exclusive, không ghi đè | `AddAsset_CopiesIntoAssets_ExclusiveCreate` |
| Asset không tồn tại → lỗi | `AddAsset_MissingSource_Throws` |
| Edge self/dup/missing bị chặn | `AddEdge_DuplicateOrMissingNode_Throws` |

## UI (user xác nhận — không chụp hình)

- Route **`/canvas/{projectName}`** (từ `/projects` → link Canvas).
- Toolbar: **+Text**, **+Asset** (chọn file ảnh/video/audio → copy vào `assets/`, exclusive), **Lưu**.
- Node text: textarea sửa nội dung; node image/video/audio: preview từ data URI (img/video controls/audio controls).
- Kéo node, nối dây từ port, zoom/pan qua Z.Blazor.Diagrams (`BlazorDiagram` + `PortRenderer`).
- Lưu → `canvas.json`; mở lại project → đúng trạng thái.
- canvas.json hỏng → báo lỗi + nút "Tạo canvas mới".

## Quyết định kỹ thuật (spike)

- **`BlazorDiagram`** (không phải `Diagram` — abstract trong v3); nodes qua `CanvasNodeModel : NodeModel` + `RegisterComponent<CanvasNodeModel, CanvasNodeWidget>`; link qua `LinkModel` với `SinglePortAnchor`.
- **Assets Z.Blazor.Diagrams không tự merge** (cơ chế `StaticWebAssetPackageManifest` cũ không được SDK xử lý) → `eng/ZBlazorDiagrams.targets` khai báo bằng `DefineStaticWebAssets` (pattern của Microsoft.AspNetCore.Components.WebView) + `CompressionEnabled=false`.
- Asset preview bằng **data URI** (project files không phải static web assets); `ReadBytesAsync` thêm vào `IWorkspaceFiles`.

## Review pass (2026-12-03)

Fresh reviewer bắt 3 Critical + 7 Important + 4 Minor → đã fix toàn bộ (commit `a9325f5`):

- C1/C2/C3: null diagram render, widget parameter contract (`Node`), lifecycle khi đổi project (generation token + @key + disable khi loading).
- I4–I9: preview URL vào model, edge Id ổn định, enum JSON string, preview cap 25MB, asset IO qua `WriteBytesAsync` (đủ guard), Delete trong textarea không xóa node.
- M11–M13: stream dispose, MIME .mov/.mkv, tách loadError/operationError.
- Tests mới: enum raw JSON, duplicate edge, asset symlink guard → **57/57 pass**.
- Artifact `canvas.json` sinh bằng chính `CreatorFlow.Core` (camelCase + `"type":"text"`).

Còn lại (ghi nhận): chưa có UI integration test bằng bUnit (chưa thêm framework); preview dùng data URI có cap 25MB (file lớn chỉ hiện tên); `IWorkspaceFiles` mở rộng interface có chủ đích (`ReadBytesAsync`/`WriteBytesAsync`).
