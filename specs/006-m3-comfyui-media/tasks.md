# Tasks: M3 — ComfyUI Media Generation

**Input**: Design documents from `/specs/006-m3-comfyui-media/`
**Prerequisites**: [plan.md](./plan.md), [spec.md](./spec.md)

**Tests**: Unit test provider với fake handler. Evidence **không screenshot** — test + artifact generation thật (ảnh + task json + log).

## Format: `[ID] [P?] [Story] Description`

---

## Phase 1: Core — task model + provider

### Task 1: T001 MediaTask model + store

- [x] T001 `MediaTask` (id, type, status, prompt, params, promptId, outputPaths[], errorMessage, createdUtc, updatedUtc), `MediaTaskStatus` enum, `MediaTaskStore`: load/save/list `mediaTasks/<id>.json` trong project.

### Task 2: T002 ComfyUiClient (REST)

- [x] T002 `ComfyUiClient`: `SubmitPromptAsync(workflowJson, clientId)` → `prompt_id` (+ xử lý `node_errors`), `GetHistoryAsync(promptId)` → output paths, `DownloadAsync(path)` → bytes, `UploadImageAsync(path)` (optional cho img2img). Bare path `/prompt`, `/history`, `/view`.

### Task 3: T003 ComfyUiMediaProvider + WS progress

- [x] T003 `ComfyUiMediaProvider`: `SubmitAsync` → tạo MediaTask + prompt_id; WS `/ws?clientId=` cập nhật `executing`/`progress`/`execution_success`/`execution_error` vào task; `DownloadAsync` → lưu vào `assets/` (atomic, exclusive) + cập nhật task outputPaths.

### Task 4: T004 [P] Test provider với fake handler (RED trước)

- [x] T004 `ComfyUiClientTests`: submit → prompt_id đúng; node_errors → exception chi tiết; history → output paths; download → bytes. Provider: task transitions pending→running→done + outputPaths. Viết test TRƯỚC implementation, xem FAIL rồi code.

**Checkpoint**: provider pass unit test với fake HTTP.

---

## Phase 2: UI — Media page + generation node

### Task 5: T005 Media.razor — real generation

- [x] T005 Media page: submit prompt → tạo task + progress từ WS (step N/M) → preview output (cap 25MB) → "Lưu vào assets" (ghi vào `assets/` của project hiện tại); task list với trạng thái + output path; lỗi mạng/kết nối báo rõ.

### Task 6: T006 Generation node trên canvas

- [x] T006 `GenerationNodeWidget.razor`: prompt + Run + progress ngay tại node; khi xong tạo asset node (image/video) có edge từ generation node; node lưu prompt/params/taskId trong `canvas.json`.

---

## Phase 3: Acceptance + evidence

### Task 7: T007 Acceptance với ComfyUI thật

- [x] T007 Với ComfyUI local của user (hỏi nếu chưa chạy): sinh ảnh từ prompt đơn giản → artifact output + task json + log progress (không screenshot). Ghi `specs/006-m3-comfyui-media/evidence/`.
  - **PASS 2026-12-04:** Qwen Image 2.1, promptId `6f57e489-afd7-4a8b-9c81-40d2b95e823c`, progress 25/25, output PNG 1024×1024 (2,452,910 bytes). Evidence: `evidence/qwen-image-2.1/`.

### Task 8: T008 Verify + commit

- [x] T008 Full suite pass (71 + mới); build 2 host 0 error; `npm run build` trước; commit theo nhóm (core+test / ui+acceptance / evidence).
  - Verified 2026-12-04: **90/90 tests pass**, Windows + Linux build **0 warning/0 error**, Vite build thành công.
  - Commits: `7ea2e17` (Core + tests), `c32305c` (UI + review/docs). Evidence Qwen Image 2.1 được đính kèm sau acceptance T007.

---

## Dependencies

- T001 → T002 → T003 → T004 (TDD).
- T005/T006 sau T003; T007 sau T005; T008 cuối.

## Notes

- User tự cài ComfyUI + model; nếu chưa có, T007 hướng dẫn cài hoặc dùng server sẵn có của user.
- Workflow template JSON do user export từ ComfyUI "Export API" đặt vào `assets/workflows/` (text2img mặc định nếu chưa có template).
