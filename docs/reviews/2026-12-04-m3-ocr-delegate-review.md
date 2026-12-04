# OCR Delegate Review — M3 ComfyUI Media Generation

**Ngày:** 2026-12-04 | **Chế độ:** OCR Delegate (host agent tự review theo pipeline OCR)
**Phạm vi:** `CreatorFlow.Core/Media`, thay đổi `Canvas` model/signature, `Media.razor`, `GenerationNodeWidget.razor`, `Canvas.razor`, CSS và test M3.

## Findings đã xử lý

### I1 — Download vào project mới lỗi vì thiếu `assets/`

- **Vị trí:** `ComfyUiMediaProvider.DownloadAsync`.
- **Hậu quả:** `WriteBytesAsync` yêu cầu parent directory tồn tại; output đầu tiên của project mới ném `DirectoryNotFoundException`.
- **Fix:** tạo `assets/` trước vòng download.
- **Regression test:** `Provider_Download_CreatesAssetsDirectoryAndSavesFile` (RED bằng `DirectoryNotFoundException`, sau đó GREEN).

### I2 — Filename có dấu cách bị cắt sai

- **Vị trí:** `ComfyUiMediaProvider.DownloadAsync`.
- **Hậu quả:** `path.Split(' ')[0]` biến `my image 0001.png` thành `my`; lưu sai tên và mất extension.
- **Fix:** tách metadata bằng `LastIndexOf(" (")`, normalize separator rồi lấy filename.
- **Regression test:** `Provider_Download_PreservesSpacesInFileName` (RED: `assets/my`, sau đó GREEN).

### I3 — Có thể bỏ lỡ `execution_success` của generation nhanh

- **Vị trí:** `ComfyUiMediaProvider.SubmitAsync`.
- **Hậu quả:** `/prompt` được gửi trước khi WS kết nối; generation hoàn tất sớm có thể để task kẹt `running`.
- **Fix:** pre-connect WS trước `/prompt`; nếu backend không có WS, vẫn submit REST và listener retry/báo lỗi rõ.
- **Regression test:** `Provider_Submit_ConnectsWebSocketBeforePostingPrompt` dùng `HttpListener` WebSocket loopback (RED khi POST trước WS, sau đó GREEN).

### I4 — History chưa có output vẫn bị đánh `done`

- **Vị trí:** `ComfyUiMediaProvider.DownloadAsync`.
- **Hậu quả:** task đang chạy có thể bị đánh `done` với `outputPaths=[]`, mất trạng thái thật.
- **Fix:** ném `InvalidOperationException` khi chưa có output, giữ nguyên trạng thái task; Media page cho phép **Kiểm tra / lấy output** để khôi phục task `running` sau khi mở lại app.
- **Regression test:** `Provider_Download_NoOutputs_DoesNotMarkTaskDone`.

### Các fix bổ sung trong cùng pass

- Đọc cả `images`, `gifs`, `videos` từ history để hỗ trợ output video.
- `/view` dùng `subfolder=` rỗng đúng cho root output thay vì `\` trên Windows.
- Bỏ qua queue `status`, binary preview và message của prompt khác; ghép WebSocket text fragments.
- Custom workflow điền prompt vào positive encoder được sampler tham chiếu; workflow video thiếu file không fallback nhầm sang text2img.
- Submit lỗi được persist thành `error`, không kẹt `pending`.
- `CanvasSignature` bao phủ prompt/workflow/taskId/params; generation node round-trip đầy đủ.
- Guard project switching/dispose trên Media page; callback canvas cũ không ghi output vào canvas mới.

## Minor / cần theo dõi

### M1 — Multi-output lỗi giữa chừng có thể cần xử lý retry tốt hơn

`DownloadAsync` ghi task sau khi hoàn tất toàn bộ output. Nếu output thứ N lỗi hoặc trùng tên exclusive, các file trước đó đã nằm trong `assets/` nhưng chưa được phản ánh đầy đủ trong `outputPaths`. Không chặn acceptance text2img một output; nên persist sau từng file và có chiến lược tên unique ở pass tiếp theo.

### M2 — Đã chốt workflow Qwen Image 2.1 theo môi trường thật

Template fallback dùng `qwen_image_2.1_int8_convrot.safetensors`, text encoder T2I `qwen3.5_9b_qwen_image_2.1_pe_t2i.int8_convrot.safetensors` và VAE `qwen_image_2.1_vae_bf16.safetensors` (25 steps, cfg 1, euler/simple). Custom workflow hỗ trợ cả `CLIPTextEncode.text` và `TextEncodeQwenImage21.prompt`.

## Focused security review

- Output filename được giảm còn tên file và mọi ghi xuống project đi qua `WorkspaceFiles`/`WorkspacePaths` (root guard, `..`/rooted-path guard, reparse-point guard).
- Query `/view` dùng `Uri.EscapeDataString`; prompt vào custom workflow qua JSON node, không nối chuỗi JSON.
- Không log API key/secret; ComfyUI URL là cấu hình local của user.
- **Không xác nhận lỗ hổng vượt trust boundary trong diff M3.** Đây là scoped review, không phải full security audit toàn repo.

## Kết luận

- **4 Important đã fix và có regression test.**
- M1 (retry multi-output) còn là minor theo dõi; M2 đã được chốt bằng workflow Qwen Image 2.1.
- **Acceptance ComfyUI thật: PASS** với Qwen Image 2.1, progress 25/25, output PNG 1024×1024 (2,452,910 bytes). Evidence: `specs/006-m3-comfyui-media/evidence/qwen-image-2.1/`.
