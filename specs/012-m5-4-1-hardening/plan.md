# M5.4.1 Remote Cancellation & Media Hardening Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Cancel đúng ComfyUI prompt khi external media task bị hủy, chứng minh remote queue behavior và real img2img mà không mở scope mới.

**Architecture:** Thêm queue-aware cancel ở `ComfyUiClient`, expose qua `IMediaProviderCancellation`, rồi gọi từ ExternalMediaService trước local compensation. Remote HTTP nằm ngoài shared lease và có timeout riêng; staged acceptance script kiểm tra queue thật và img2img thật.

**Tech Stack:** .NET 10/C#, existing ComfyUI REST/WebSocket, xunit v3/MTP, PowerShell acceptance harness, real ComfyUI + ffprobe.

**Spec:** [spec.md](./spec.md) — thiết kế đã được user duyệt 2026-12-15.

## Global Constraints

- Chỉ cancel đúng `promptId` từ `/queue`; pending → `POST /queue` với `{"delete":["<promptId>"]}`, running → `POST /interrupt` với JSON `{"prompt_id":"<promptId>"}`, absent → `AlreadyCompleted` và không POST. Targeted interrupt bắt buộc để tránh TOCTOU giữa queue read và interrupt.
- Xác nhận lại `/queue` trước khi trả `Confirmed`; không giả confirmed khi prompt vẫn tồn tại hoặc remote verification lỗi.
- `IMediaProviderCancellation.CancelAsync(task, ct) → Task<ComfyUiCancellationResult>` với `Confirmed|AlreadyCompleted`; `mediaTask.Params["remoteCancellation"] = confirmed|already_completed|failed`.
- Remote cancel timeout 10s với `CancellationToken.None`, ngoài shared lease; remote failure vẫn phải local cleanup và sanitized.
- Không raw workflow/provider URL/PID/shell/model install. Không fake real acceptance. text2video/img2video = `needs-validation-models` khi WAN/CLIP Vision vắng mặt.
- Full old+new tests, npm, sequential Windows/Linux builds 0 errors; không merge/push nếu user chưa chọn.

## Review Focus

- Prompt A hoàn tất trước cancel và prompt B bắt đầu sau đó → targeted `prompt_id=A` no-op trên server thật, B tiếp tục và hoàn tất; nếu B bị interrupt thì running cancel là failed/unsupported, không Confirmed (T001/T003).
- Pending-delete/interrupt trả HTTP success nhưng prompt vẫn trong queue → không `Confirmed` (T001).
- Cancel trước Submit return, trong poll và ngay sau runner return đều gọi remote trước local compensation (T002).
- Remote timeout/failure vẫn xóa local staging/published outputs và không lộ provider error/secrets (T002).
- img2img dùng uploaded filename thật từ provider, output khác input và có ffprobe/linkage (T003).

---

### Task 1: Queue-aware ComfyUI prompt cancellation

**Files:**
- Create: `CreatorFlow.Core/Media/ComfyUiCancellationResult.cs`
- Modify: `CreatorFlow.Core/Media/ComfyUiClient.cs`
- Test: `CreatorFlow.Test/ComfyUiClientTests.cs`

**Interfaces:**
- `ComfyUiCancellationResult { Confirmed, AlreadyCompleted }`
- `ComfyUiClient.CancelPromptAsync(string promptId, CancellationToken ct = default) → Task<ComfyUiCancellationResult>`

- [ ] **Step 1 — RED:** fake HTTP tests cho pending delete, running interrupt, absent no-POST, success-response nhưng prompt vẫn present → error, prompt A absent/prompt B present → B không bị ảnh hưởng.
- [ ] **Step 2 — implement:** parse `/queue`, dispatch đúng endpoint/body rồi re-read queue để xác nhận; validate promptId non-empty và sanitize errors.
- [ ] **Step 3 — focused GREEN:** `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj --filter "FullyQualifiedName~ComfyUiClientTests"`.
- [ ] **Step 4 — commit `feat(mcp): cancel comfyui prompts by queue state`.**

### Task 2: Provider và external cancellation integration

**Files:**
- Modify: `CreatorFlow.Core/Media/IMediaProvider.cs`
- Modify: `CreatorFlow.Core/Media/ComfyUiMediaProvider.cs`
- Modify: `CreatorFlow.Core/ExternalMcp/ExternalMediaService.cs`
- Test: `CreatorFlow.Test/ExternalMcp/ExternalMediaServiceTests.cs`

**Interfaces:**
- `IMediaProviderCancellation.CancelAsync(MediaTask task, CancellationToken ct = default) → Task<ComfyUiCancellationResult>`
- `mediaTask.Params["remoteCancellation"] = confirmed|already_completed|failed`

- [ ] **Step 1 — RED:** missing PromptId no-op; remote called before local compensation; cancel during poll and immediately-after-runner-return; remote timeout/failure vẫn cleanup; no shared lease during remote HTTP; no raw error.
- [ ] **Step 2 — implement:** provider delegates to client; ExternalMediaService dùng bounded 10s remote cancel rồi compensation hiện có, ghi status vào Params và giữ ExternalTask canceled sau cleanup.
- [ ] **Step 3 — focused GREEN:** media/provider/manager suites pass; full DEFAULT suite once.
- [ ] **Step 4 — commit `fix(mcp): cancel remote generation before media cleanup`.**

### Task 3: Real remote-cancel và img2img evidence

**Files:**
- Modify: `specs/011-m5-4-mcp-server/run-external-acceptance.ps1`
- Modify if real graph validation requires it: `CreatorFlow.Core/Media/WorkflowTemplates.cs`, `CreatorFlow.Test/WorkflowTemplatesTests.cs`
- Create: `specs/012-m5-4-1-hardening/evidence/`

**Interfaces:**
- `-Stage Hardening -EvidenceDirectory specs/012-m5-4-1-hardening/evidence` tái sử dụng real host/settings/provider. Evidence `011` được giữ nguyên; mọi hardening artifacts và verification matrix mới chỉ ghi vào `012`.

- [ ] **Step 1 — RED/preflight:** đối chiếu evidence cũ `remoteCancellation=not_exercised` và thêm acceptance assertions còn thiếu. Không submit job trước khi safe remote cleanup đã sẵn sàng; không giả PASS khi prompt đã hoàn tất trước cancel hoặc model vắng mặt.
- [ ] **Step 2 — real cancel:** submit text2img, cancel khi còn pending/running, xác nhận prompt absent `/queue`, external canceled, Params confirmed, không published output; tối đa 3 lần nếu prompt kết thúc sớm.
- [ ] **Step 3 — real img2img:** dùng generated PNG, output mới khác hash, ffprobe và MediaTaskId/output linkage. Nếu graph/model incompatibility là defect thật, thêm regression trước khi sửa template và rerun; không đổi evidence để che lỗi. Ghi text2video/img2video `needs-validation-models` từ inventory thật.
- [ ] **Step 4 — sanitized evidence vào đúng `012` + secret scan + commit `test(mcp): add media hardening evidence`.**

### Task 4: Verification và convergence

**Files:**
- Modify: `specs/012-m5-4-1-hardening/{tasks.md,checklists/requirements.md}`
- Create: `docs/reviews/2026-12-15-m5-4-1-hardening-review.md`

- [ ] **Step 1:** focused suites → full DEFAULT → npm → sequential Windows/Linux builds 0 errors.
- [ ] **Step 2:** independent spec/security review cho prompt ownership, completion/cancel race, lease cleanup, secret handling và evidence thật; fix Critical/Important bằng regression.
- [ ] **Step 3:** cập nhật final review, commit `docs(mcp): complete media hardening review`; giữ remote video/models limitations rõ ràng và không merge/push nếu user chưa chọn.
