# M6.1A — Final spec/security review và convergence

- **Branch:** `013-m6-1a-file-handlers`
- **Code được review cuối:** `b341a63583ccad5cb25c68cce74c1eaf98577cc1` (`b341a63`)
- **Phạm vi:** `CreatorFlow.PluginSdk`, built-in file handlers/registry, bounded text/Markdown preview, Assets và Canvas integration.
- **Quyết định convergence:** **APPROVED**. T001–T004 đáp ứng spec trong phạm vi đã kiểm chứng; finding cuối về unsupported data URI đã được sửa và re-review `ADDRESSED`; security diff review có **0 findings**.
- **Ngoài phạm vi:** M6.1B plugin loading/AssemblyLoadContext, third-party execution, marketplace, Razor plugin UI và M6.2 previs.

## 1. T001–T004

| Task | Kết quả convergence |
|---|---|
| **T001 — PluginSdk và registry** | PluginSdk net10 thuần không reference Core/MAUI/ASP.NET; `CanvasNodeType` giữ namespace cũ. Built-ins dùng exact allowlist, ordinal case-insensitive; mọi preview path đi qua workspace guard trước handler selection. Text/Markdown đọc tối đa 65.537 byte, cap nội dung 65.536 byte và trả sanitized `preview_too_large`. |
| **T002 — Assets integration** | Assets dùng registry cho kind/icon/preview, giữ image data URI và media metadata/path. Windows/Linux dùng cùng singleton qua explicit factory, tránh MS DI inject empty handler sequence làm mất built-ins; DI smoke test chứng minh `.png → Image` và singleton identity. |
| **T003 — Canvas mapping** | Import dùng `FilePreview.NodeType`, giữ `CanvasStore.AddNode`, 25 MiB limit và supported data URIs. Unknown vẫn map legacy `CanvasNodeType.Image`; `.gif`/unsupported không tạo image data URI khi import hoặc reload. |
| **T004 — Verification/review** | Focused suites, full DEFAULT, npm và sequential Windows/Linux builds đã chạy trên code cuối. Independent spec review đã đóng finding; final security diff có 0 findings. |

## 2. Review findings đã đóng

1. **Path-guard ordering:** registry validate no-escape/no-reparse trước handler selection, bao phủ built-in, custom handler và unsupported fallback.
2. **DI built-in preservation:** cả hai host dùng `AddSingleton(_ => new FileHandlerRegistry())`; test resolve qua `ServiceCollection` thật ngăn registry rỗng.
3. **GIF/unsupported contract:** `.gif` cố ý là `unsupported_extension`. Canvas giữ unknown→Image node mapping nhưng bỏ qua data-URI construction trước khi đọc bytes cho `FilePreviewKind.Unsupported`; regression kiểm tra cả import và reload.

Không còn Critical/Important finding mở trong các scoped re-reviews. Security review giả định attacker có thể cung cấp workspace asset paths, canvas document data và asset bytes nhưng không có sẵn code execution hoặc outside-workspace read access.

## 3. Verification cuối tại `b341a63`

| Gate | Kết quả |
|---|---|
| Registry + Canvas sau unsupported-preview fix | **38/38 + 8/8 PASS** |
| `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj --no-build` | **926/926 PASS**, 0 failed, 0 skipped ở full rerun |
| `npm --prefix CreatorFlow.UI/vite-project run build` | **PASS**, Vite build thành công |
| `dotnet build CreatorFlow.App/CreatorFlow.App.csproj -f net10.0-windows10.0.19041.0` | **PASS**, 0 warnings, 0 errors |
| `dotnet build CreatorFlow.App.Linux/CreatorFlow.App.Linux.csproj` | **PASS tuần tự sau Windows**, 0 warnings, 0 errors |
| Independent spec re-review | **ADDRESSED**, không có new Critical/Important breakage |
| Final security diff review | **0 findings** |

Full run đầu trên HEAD cuối có **925/926 PASS** do `WindowsOwnedProcessTests.Start_ArgumentReportMode_RoundTripsExactArgvFromApplicationPathWithSpaces` không xóa được `CreatorFlow.McpTestServer.exe` vì file lock. Đúng test này pass isolated **1/1**, sau đó full DEFAULT rerun pass **926/926**. Không có production/test change nào được thêm để che failure này.

Logs cuối nằm tại `C:\Users\trucn\AppData\Local\Temp\opencode\m61a-b341a63-*`; SDD reports nằm dưới `.superpowers/sdd/plan/`.

## 4. Giới hạn còn lại

- Chưa có visual browser/Windows/WSLg E2E; bUnit thay shell `DiagramCanvas`/`AgentChat`, nên không bảo chứng file-picker và layout thật.
- Windows MCP process/file-lock flake vẫn là rủi ro môi trường đã biết, ngoài phạm vi M6.1A; isolated và full rerun evidence không đồng nghĩa root cause đã được sửa.
- Chưa có third-party plugin loading hoặc execution; đây là non-goal, không phải chức năng thiếu của M6.1A.
- Convergence commit không merge, push hoặc xóa branch; người dùng quyết định bước tích hợp tiếp theo.
