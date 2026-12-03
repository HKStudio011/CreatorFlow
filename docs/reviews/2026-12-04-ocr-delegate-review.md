# OCR Delegate Review — CreatorFlow Personal (range `60be27e..HEAD`)

**Ngày:** 2026-12-04 | **Chế độ:** OCR Delegate (host agent tự review theo pipeline OCR)
**Phạm vi:** 68 file thay đổi (+4911/-9) — tập trung source chính: `CreatorFlow.Core/{Agents,Canvas,Workspace}`, `CreatorFlow.UI/Components/{Canvas,Pages}`, `eng/`.

## Findings

### Important

#### I1. `AgentChat` chỉ phát hiện thay đổi **số lượng node**, bỏ qua thay đổi **nội dung node**

- **Vị trí:** `CreatorFlow.UI/Components/Canvas/AgentChat.razor` (hàm `Send`, biến `lastKnownNodeCount`).
- **Mô tả:** Điều kiện refresh `if (Document.Nodes.Count != lastKnownNodeCount` chỉ đúng khi agent **tạo/xóa node**. Khi agent gọi `update_text_node` (sửa nội dung node hiện có), số lượng node không đổi → diagram không rebuild, `OnChanged` không được gọi → UI vẫn hiển thị nội dung cũ.
- **Hậu quả:** User thấy node không được cập nhật dù agent đã sửa; nếu bấm **Lưu**, `SaveAsync` cũng chỉ rebuild khi số node đổi (xem I2) nên nội dung mới bị ghi đè bởi nội dung cũ từ diagram cũ.
- **Fix:** Theo dõi **chữ ký nội dung** thay vì chỉ số lượng: ví dụ `signature = string.Join("|", Document.Nodes.Select(n => n.Data.TextContent))` và so sánh với giá trị trước đó. Khi signature khác → rebuild + `OnChanged`.

#### I2. `SaveAsync` chỉ rebuild diagram khi số node đổi → mất chỉnh sửa nội dung khi Lưu

- **Vị trí:** `CreatorFlow.UI/Components/Pages/Canvas.razor` (`SaveAsync`).
- **Mô tả:** Điều kiện `if (_document.Nodes.Count != _diagram.Nodes.Count` quyết định có rebuild trước khi sync diagram → document. Nếu agent sửa nội dung node (không đổi số lượng), diagram vẫn giữ nội dung cũ → khi Lưu, `_document.Nodes = models.Select(m => m.Node)` ghi lại nội dung cũ lên `canvas.json`.
- **Fix:** Cùng một chữ ký nội dung như I1 — rebuild khi chữ ký khác (hoặc luôn rebuild trước khi Lưu nếu chi phí chấp nhận được). Test: `update_text_node` → Save → nội dung mới phải vào `canvas.json`.

### Minor

#### M1. `LlmClientFactory` không validate `llmBaseUrl`

- **Vị trí:** `CreatorFlow.Core/Agents/LlmClientFactory.cs:20-24`.
- **Mô tả:** `new Uri(settings.LlmBaseUrl)` ném `UriFormatException` nếu URL sai định dạng, lỗi nổi lên khi DI resolve (app crash lúc khởi động) thay vì thông báo cấu hình rõ ràng.
- **Fix:** Bắt `UriFormatException` và ném `ArgumentException($"llmBaseUrl '{...}' không hợp lệ (ví dụ http://localhost:1234/v1)")`.

#### M2. `HandleAgentChanged` rebuild diagram + asset URL theo từng chunk khi agent tạo nhiều node

- **Vị trí:** `CreatorFlow.UI/Components/Pages/Canvas.razor` (`HandleAgentChanged`).
- **Mô tả:** Mỗi khi số node đổi trong lúc stream, toàn bộ diagram + data-URI assets được dựng lại — với agent tạo hàng chục node, đây là nhiều lần rebuild + đọc lại file asset (I/O lặp).
- **Fix:** Debounce refresh (ví dụ chỉ rebuild sau khi stream kết thúc hoặc sau N ms không thay đổi), giữ rebuild khi Lưu.

## Đã kiểm tra và KHÔNG thấy lỗi

- **AgentRuntime.cs:** `try/finally` lưu partial assistant khi stream lỗi; history map role đúng (User/Assistant/System/Tool); guard message rỗng.
- **LlmClientFactory.cs:** chỉ tạo client 1 lần (DI singleton); `StripAuthorizationHandler` chỉ khi key rỗng; không rò rỉ key.
- **CanvasStore.cs:** atomic asset copy qua `WriteBytesAsync` (có guard); `AddEdge` validate self/dup/missing; `RemoveNode` xóa kèm edge.
- **WorkspaceFiles.cs:** atomic write + exclusive create + temp cleanup trong `finally`; `EnsureNoReparsePoints` chặn junction; `EnsureNotRoot` chặn thao tác lên root.
- **WorkspacePaths.cs:** `ResolveWithin` chặn rooted path + `..` + trailing separator; `FindRepositoryRoot` đúng.
- **ProjectStore.cs:** validate tên (ký tự cấm, `.`, `..`, trailing dot/space) + bắt buộc direct child của workspace root.
- **CanvasNodeWidget.razor:** `@onkeydown:stopPropagation` trên textarea (Delete không xóa node).
- **AgentChat.razor:** `SelectSession` nạp đúng session vào `current`; disable thao tác khi `sending`.

## Kết luận

- **2 Important** (I1, I2) cùng gốc: chỉ phát hiện thay đổi **số lượng node**, bỏ qua thay đổi **nội dung node** → cần 1 fix chung (chữ ký nội dung).
- **2 Minor** (M1 validate URL, M2 debounce rebuild).
- Đề xuất: fix I1+I2 trong một pass (kèm regression test `update_text_node → Save`), M1 kèm theo; M2 ghi vào backlog debounce.
