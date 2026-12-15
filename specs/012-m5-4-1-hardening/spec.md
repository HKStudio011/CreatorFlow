# M5.4.1 — Remote Cancellation & Media Hardening Spec

## Intent và kết quả mong muốn

Đóng hai giới hạn còn lại của M5.4 mà không mở scope protocol/workflow mới:

1. `cancel_task` trên media generation phải chủ động dừng prompt tương ứng trên ComfyUI, không chỉ dừng local wait/listener.
2. Kiểm chứng img2img trên provider thật; ghi rõ text2video/img2video khi thiếu model thay vì claim tương thích.

## User decisions đã duyệt

- Dùng real ComfyUI và real artifacts, không fake provider/model response.
- Remote cancel phải queue-aware để không dừng prompt của ngườ i dùng khác hoặc job mới đã thay thế prompt cũ.
- Không cài model, không đổi provider URL, không raw workflow JSON, không custom FFmpeg args, không shell/process execution.
- Nếu model unavailable, ghi `needs-validation-models`; không nâng status bằng unit tests.

## Approaches đã cân nhắc

- **A — Queue-aware remote cancel (chọn):** đọc `/queue`, chỉ cancel đúng `promptId`, rồi xác nhận prompt không còn trong queue.
- **B — Luôn POST `/interrupt`:** loại vì có thể dừng job không thuộc sở hữu prompt hoặc job mới sau khi prompt cũ đã hoàn tất.
- **C — Giữ local-only cancellation:** loại vì remote generation vẫn tiêu tốn tài nguyên sau khi external task đã canceled.

## Functional requirements

### FR-001 — Safe ComfyUI prompt cancellation

- `ComfyUiClient.CancelPromptAsync(promptId, ct)` đọc `GET /queue` và so khớp chính xác `promptId`.
- Prompt trong `queue_pending`: `POST /queue` với JSON `{"delete":["<promptId>"]}`.
- Prompt trong `queue_running`: `POST /interrupt` với JSON `{"prompt_id":"<promptId>"}`. Targeted form bắt buộc: server chỉ interrupt nếu ID đó đang chạy và no-op khi prompt cũ đã hoàn tất, tránh TOCTOU giữa queue read và interrupt.
- Prompt không còn trong queue: trả `AlreadyCompleted`, không phát request cancel nào.
- Sau pending-delete/interrupt, đọc lại `/queue` và chỉ trả `Confirmed` khi prompt đã biến mất. Không tìm thấy sau xác nhận → sanitized error, không giả `Confirmed`.
- Không dừng prompt khác, không PID/shell và không log prompt/workflow/secrets.

### FR-002 — External cancellation integration

- `IMediaProviderCancellation.CancelAsync(task, ct)` dùng `PromptId` hiện có; thiếu PromptId coi như `AlreadyCompleted`.
- ExternalMediaService gọi remote cancel trước local compensation cả khi cancel trước return lẫn manager finalizer sau return.
- Remote HTTP không giữ shared agent-run lease; timeout riêng **10 giây** với `CancellationToken.None` để cleanup không bị token đã canceled chặn.
- `mediaTask.Params["remoteCancellation"]` = `confirmed|already_completed|failed`.
- Remote failure không được chặn local listener/staging/published cleanup; error/audit luôn sanitized. ExternalTask vẫn `canceled + CompletedUtc` sau cleanup, không phải Done.

### FR-003 — Real hardening acceptance

- Submit real `text2img`, gọi `cancel_task` khi prompt còn pending/running, xác nhận prompt biến mất khỏi `/queue`, external canceled, `remoteCancellation=confirmed`, không published output.
- Chứng minh targeted semantics trên server thật bằng replacement race có kiểm soát: queue read ghi nhận A running, A hoàn tất và B bắt đầu trước POST `/interrupt` với `prompt_id=A`. B phải tiếp tục chạy và hoàn tất thành công; A absent. Nếu server ignore `prompt_id` và B bị interrupt, running cancel là `failed/unsupported`, không được trả `Confirmed`.
- Nếu prompt kết thúc trước cancel, kết quả chỉ là `already_completed` và không được tính là remote-cancel PASS; có thể retry tối đa 3 lần.
- Chạy real `img2img` từ generated PNG đã có: output mới, hash khác input, metadata/ffprobe hợp lệ, MediaTaskId/output linkage đúng.
- Inventory ngày 2026-12-15 có Qwen nhưng không có WAN/CLIP Vision phù hợp cho text2video/img2video. Hai mode này ghi `needs-validation-models`, không submit giả và không cài model.

### FR-004 — Verification và evidence

- Full old+new tests, npm, sequential Windows/Linux builds 0 errors.
- Evidence sanitized: remote queue trước/sau, ExternalTask/MediaTask, img2img task/output/ffprobe, verification matrix và logs không secrets.
- Review riêng cho ownership của prompt, race completion/cancel, lease cleanup và secret handling.
- Không push/merge cho tới khi user chọn sau convergence.

## Non-goals

- A2A, plugin/previs, public Internet, OAuth, model download/manager, custom workflows, video-generation acceptance khi thiếu model.
- Không thay đổi contract read/write/agent/timeline/external MCP đã hoàn tất ngoài cancellation cần thiết.

## Acceptance matrix

| Hạng mục | PASS yêu cầu |
|---|---|
| Safe pending/running/not-found behavior | Queue-aware unit/integration tests, không cancel prompt khác |
| External cancellation | Remote trước local cleanup, 10s bound, lease cleanup, no Done/outputs |
| Real remote cancel | Prompt biến mất khỏi `/queue`, external canceled, không published output |
| Real img2img | Output mới khác input, ffprobe đọc được, linkage đúng |
| text2video/img2video | `needs-validation-models` khi WAN/CLIP Vision vắng mặt |
| Full verification | Tests/npm/builds PASS và review không Critical/Important mở |
