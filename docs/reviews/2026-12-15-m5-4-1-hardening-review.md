# M5.4.1 — Final spec/security review và convergence

- **Branch:** `012-m5-4-1-hardening`
- **Code được review cuối:** `9c20a0610ad9035a31f28a2ff20935f0a53eb10b` (`9c20a06`)
- **Phạm vi:** remote ComfyUI cancellation, media cleanup, real pending/running/img2img acceptance và targeted stale-ID ownership proof.
- **Quyết định convergence:** **APPROVED**. Spec review approve targeted `prompt_id`; security gate có **0 findings** sau real A/B replacement proof. **T001–T004 đã hoàn thành** trong phạm vi đã kiểm chứng.
- **Bằng chứng chính:** `specs/012-m5-4-1-hardening/evidence/verification.json`, `targeted-interrupt-contract.json`, `targeted-server-proof.json`, `remote-cancel-results.json`, `img2img-results.json` và `secret-scan.json`.

## 1. T001–T004

| Task | Kết quả convergence |
|---|---|
| **T001 — Queue-aware client** | `ComfyUiClient.CancelPromptAsync` phân biệt pending/running/absent: pending dùng `POST /queue` với delete đúng ID; running dùng targeted `POST /interrupt` với `{"prompt_id":"<promptId>"}`; absent trả `AlreadyCompleted` và không POST. Các regression bao phủ ownership, pending/running/absent và post-cancel verification. |
| **T002 — External cancellation integration** | `IMediaProviderCancellation` được gọi trước local compensation. Remote cancel có giới hạn 10 giây, không giữ shared lease trong remote HTTP, vẫn cleanup khi timeout/failure và chỉ ghi `remoteCancellation=confirmed|already_completed|failed` sanitized. |
| **T003 — Real hardening acceptance** | Real pending và running cancellation đều PASS; prompt sở hữu biến mất khỏi `/queue`, ExternalTask canceled sau cleanup và không published output cho cancel. Real img2img tạo PNG mới khác hash input, ffprobe đọc được và MediaTask/output linkage đúng. Evidence được sanitize và secret scan PASS. |
| **T004 — Verification và convergence** | Full DEFAULT 873/873 PASS, npm PASS, sequential Windows/Linux builds 0 errors. Spec/security reviews đã đóng; tài liệu convergence giữ nguyên các giới hạn validation còn lại. Deadline regression cũng được lặp lại 5/5 sau khi loại bỏ race outer wait. |

## 2. Queue-aware cancel và async confirmation

Cancellation không dựa vào HTTP success như bằng chứng prompt đã dừng. Sau pending-delete hoặc running interrupt, client đọc lại `/queue` bất đồng bộ và chỉ trả `Confirmed` khi đúng prompt không còn trong queue. Nếu prompt vẫn tồn tại hoặc không thể xác nhận trong cancellation bound, client báo lỗi sanitized thay vì giả `Confirmed`.

Targeted running interrupt là một phần bắt buộc của ownership boundary: global/null-body interrupt không còn được dùng. Request chứa đúng `prompt_id` đã quan sát ở `queue_running`, giảm nguy cơ dừng replacement job khi completion và cancel xảy ra xen kẽ.

## 3. Targeted TOCTOU regression và real A/B stale-ID proof

Deterministic regression `CancelPrompt_TargetCompletedAndOtherPromptStartsBeforeInterrupt_TargetsOriginalPrompt` mô phỏng A được quan sát running, A hoàn tất và B thay thế trước khi interrupt được xử lý. Assertion yêu cầu request mang `prompt_id=A`, B không bị interrupt và kết quả chỉ confirmed sau queue verification.

Real A/B proof trên ComfyUI được cấu hình xác nhận cùng race ngoài unit test:

1. Queue read ghi nhận A running và interrupt được giữ trước khi forward.
2. A hoàn tất; B bắt đầu trước targeted `POST /interrupt` chứa stale `prompt_id=A`.
3. A absent sau interrupt; B vẫn chạy, tiếp tục hoàn tất tự nhiên và tạo output PNG thật non-empty.
4. `targeted-server-proof.json` ghi `targetedServerCapability=pass`, `bStatus=completed` và output evidence/hash tương ứng; không submit negative prompt ngoài phạm vi.

Security gate đạt **0 findings sau proof này**. Spec review approve targeted `prompt_id` và cách xử lý server không hỗ trợ đúng semantics là `failed/unsupported`, không phải `Confirmed`.

## 4. Real acceptance và security gate

| Hạng mục | Kết quả | Bằng chứng/giới hạn |
|---|---|---|
| Real pending cancel | **PASS** | Owned prompt absent khỏi `/queue`; external canceled + `CompletedUtc`; `remoteCancellation=confirmed`; không published output. |
| Real running interrupt | **PASS** | Targeted `prompt_id`, async queue confirmation và sanitized terminal state. |
| Real stale-ID A/B replacement | **PASS** | Stale A không làm B dừng; B hoàn tất và có real output. |
| Real img2img | **PASS** | Output khác input hash, ffprobe-readable, MediaTaskId/output linkage đúng. |
| Secret scan | **PASS, 0 findings** | Scan trong phạm vi script, report và sanitized evidence; không phải bảo chứng ngoài artifact/pattern đã kiểm tra. |
| Independent spec/security reviews | **APPROVED / 0 findings** | Không còn finding chặn convergence sau targeted replacement proof. |

## 5. Verification cuối

| Gate | Kết quả |
|---|---|
| `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj` | **873/873 PASS**, 0 failed, 0 skipped |
| `npm run build` trong `CreatorFlow.UI/vite-project` | **PASS** |
| `dotnet build CreatorFlow.App/CreatorFlow.App.csproj -f net10.0-windows10.0.19041.0` | **PASS**, 0 errors |
| `dotnet build CreatorFlow.App.Linux/CreatorFlow.App.Linux.csproj` | **PASS tuần tự sau Windows**, 0 errors |
| Spec review | **APPROVED** targeted `prompt_id` |
| Security gate | **0 findings** |

## 6. Cooperative remote-cancellation deadline

Merged verification phát hiện race: outer `WaitAsync(10s, CancellationToken.None)` có thể hoàn tất trước callback `CancelAfter`, dispose CTS và khiến provider không bao giờ thấy token bị hủy. Commit `9c20a06` bỏ outer wait dư thừa và giữ trực tiếp `await cancellation.CancelAsync(task, timeout.Token)` với cùng deadline 10s. Remote vẫn chạy trước local compensation; mọi failure vẫn được catch và cleanup tiếp tục.

Regression timeout lặp lại **5/5** xác nhận `CancelTokenCanceled=true`, focused media/client **98/98**, full DEFAULT **873/873** và real Hardening PASS. Đây là **cooperative deadline**, không phải hard wall-clock timeout: provider ngoài cooperative-cancellation contract có thể làm await kéo dài; built-in ComfyUI truyền token qua HTTP, polling và delay nên tuân thủ contract.

## 7. Remaining validation — không chuyển thành PASS

- `text2video`: **`needs-validation-models`** vì inventory không có WAN models phù hợp; không submit giả và không cài model.
- `img2video`: **`needs-validation-models`** vì thiếu WAN/CLIP Vision phù hợp; không submit giả và không cài model.
- Chỉ implementation ComfyUI được cấu hình trong acceptance hiện tại đã được kiểm chứng. **Không có implementation ComfyUI nào khác được verify**, và kết quả targeted semantics không được suy rộng sang server/provider khác.
- Không merge, push hoặc xóa branch trong convergence commit; người dùng quyết định bước tích hợp tiếp theo.
