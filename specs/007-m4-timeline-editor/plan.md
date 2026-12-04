# M4 Timeline Editor & MP4 Export Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Dựng timeline 1 video track + 1 audio track, lưu `timeline.json`, preview cơ bản và export MP4 H.264/AAC đúng thứ tự bằng FFmpeg.

**Architecture:** Core giữ model/store/probe/export để test bằng fake process runner. `FFmpegExportService` normalize từng clip vào `exports/.work/<taskId>`, concat theo order rồi mux audio; Razor chỉ điều phối project, hiển thị preview/progress và gọi Core.

**Tech Stack:** .NET 10/C#, `System.Diagnostics.Process`, `System.Text.Json`, xunit v3, Razor/Blazor, FFmpeg + FFprobe 9.0.1.

**Spec:** [spec.md](./spec.md) — là design doc duy nhất và đã được user duyệt 2026-12-04.

## Global Constraints

- Core `net10.0` thuần, không reference MAUI/ASP.NET; one-way App → UI → Core.
- Docs/plan tiếng Việt; identifiers tiếng Anh + XML doc comments cho public API.
- Ảnh `png/jpg/jpeg/webp/bmp`; video `mp4/webm/mov/mkv`; audio `mp3/wav/ogg/m4a/flac`.
- Image clip mặc định 4s, cho phép 0.1–60s; video dùng toàn bộ duration và probe khi thêm + trước export.
- Export 1920×1080, 24fps, H.264/yuv420p, giữ tỷ lệ + black bars; audio AAC 48kHz stereo, pad/cắt theo video.
- Không screenshot; evidence = tests + MP4 + ffprobe JSON + timeline JSON + log + kiểm tra màu frame.
- `npm run build` trước `dotnet build`; test dùng `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj`.

## Review Focus

- Video duration `NaN`/0/âm hoặc FFprobe thiếu → reject rõ, không tạo `start` sai; test ở T002/T004.
- Asset path `../`, rooted path hoặc symlink → không đọc/ghi ngoài project; test ở T001/T004.
- Audio ngắn hơn video → dùng `apad` + `-t <videoDuration>`, tuyệt đối không `-shortest`; test ở T004.
- Export lỗi giữa chừng → status `error`, giữ timeline, không đổi tên file thành MP4 thành công giả; test ở T004.
- Hai clip cùng asset hoặc move về đầu/cuối → instance id riêng, order/start vẫn đúng; test ở T001.

---

### Task 1: Timeline model, media allowlist và store

**Files:**
- Create: `CreatorFlow.Core/Timeline/{TimelineClip,TimelineDocument,TimelineStore,MediaAssetTypes}.cs`
- Test: `CreatorFlow.Test/TimelineStoreTests.cs`

**Interfaces:**
- Produces: `MediaAssetKind { Image, Video, Audio, Unknown }`, `MediaAssetTypes.GetKind(string path)`.
- Produces: `TimelineClip { Id, AssetPath, Duration, Order, Start }`; `TimelineDocument { VideoClips, AudioClip }`.
- Produces: `TimelineStore(IWorkspaceFiles files)` với `LoadAsync()/SaveAsync()/AddImage()/AddVideo()/SetAudio()/RemoveClip()/MoveClip()/SetImageDuration()/RecalculateStarts()`.

- [ ] **Step 1 — RED:** viết test round-trip; add ảnh A/B cùng asset; move B lên đầu; assert order/start `B=0,A=4`; duration ngoài 0.1–60 bị reject; allowlist đúng từng extension; path `../outside.mp4` bị reject.
- [ ] **Step 2 — chạy filter `FullyQualifiedName~TimelineStoreTests`**, xác nhận FAIL do thiếu model/store.
- [ ] **Step 3 — implement tối thiểu:** model + atomic `timeline.json`; add/remove/move/set audio; `RecalculateStarts()` tính cộng dồn từ 0; `MediaAssetTypes` dùng ordinal-ignore-case.
- [ ] **Step 4 — chạy lại test**, xác nhận GREEN và toàn bộ suite không regression.
- [ ] **Step 5 — commit `feat(m4): add timeline document and store`.**

### Task 2: Process runner và FFprobe media probe

**Files:**
- Create: `CreatorFlow.Core/Media/{IProcessRunner,ProcessResult,ProcessRunner,IMediaProbe,FfprobeMediaProbe}.cs`
- Modify: `CreatorFlow.Core/Workspace/AppSettings.cs`
- Test: `CreatorFlow.Test/FfprobeMediaProbeTests.cs`, `AppSettingsTests.cs`

**Interfaces:**
- Produces: `IProcessRunner.RunAsync(ProcessStartInfo, CancellationToken) → ProcessResult { ExitCode, StandardOutput, StandardError }`.
- Produces: `FfprobeMediaProbe(IProcessRunner runner, string ffprobePath)` và `IMediaProbe.GetDurationAsync(string absolutePath, CancellationToken) → Task<double>`.
- Settings: `FFmpegPath="ffmpeg"`, `FFprobePath="ffprobe"`.

- [ ] **Step 1 — RED:** fake runner trả JSON `{"format":{"duration":"5.25"}}` → 5.25; exit != 0, duration 0/NaN → `InvalidOperationException`; assert executable và args `-v error -show_entries format=duration -of json`.
- [ ] **Step 2 — chạy test**, xác nhận FAIL đúng lý do.
- [ ] **Step 3 — implement:** Process dùng `ArgumentList`, không shell, redirect stdout/stderr, cancel kill process tree; probe parse invariant culture; thêm settings round-trip.
- [ ] **Step 4 — chạy test + probe thật `ffprobe -version`**, xác nhận GREEN và binary khả dụng.
- [ ] **Step 5 — commit `feat(m4): add ffprobe process abstraction`.**

### Task 3: Timeline edit service và Settings UI

**Files:**
- Create: `CreatorFlow.Core/Timeline/TimelineEditor.cs`
- Modify: `CreatorFlow.UI/Components/Pages/Settings.razor`, `CreatorFlow.Test/AppSettingsTests.cs`
- Test: `CreatorFlow.Test/TimelineEditorTests.cs`

**Interfaces:**
- Consumes: T001 store/types + T002 probe.
- Produces: `TimelineEditor(TimelineStore store, IMediaProbe probe)` và `AddAssetAsync(TimelineDocument, string assetPath)`; ảnh thêm 4s, video probe duration, audio thay clip nền.

- [ ] **Step 1 — RED:** thêm ảnh không gọi probe; video probe 5.25; audio thay clip cũ; extension unknown và probe lỗi → throw, document không đổi.
- [ ] **Step 2 — chạy test**, xác nhận FAIL.
- [ ] **Step 3 — implement service + Settings inputs FFmpeg/FFprobe**, Save gọi `AppSettings.Save()`, lỗi hiển thị rõ.
- [ ] **Step 4 — test + build UI project**, xác nhận GREEN.
- [ ] **Step 5 — commit `feat(m4): add timeline editing service and ffmpeg settings`.**

### Task 4: FFmpeg normalize + concat + audio mux

**Files:**
- Create: `CreatorFlow.Core/Timeline/{ExportTask,ExportResult,FFmpegExportService}.cs`
- Test: `CreatorFlow.Test/FFmpegExportServiceTests.cs`

**Interfaces:**
- Consumes: T001–T002.
- Produces: `FFmpegExportService(IWorkspaceFiles files, IMediaProbe probe, IProcessRunner runner, string ffmpegPath)` với `ExportAsync(TimelineDocument, IProgress<ExportTask>?, CancellationToken) → Task<ExportResult>`.
- Produces: `ExportTask { Id, Status, CurrentClip, Progress, OutputPath, ErrorMessage }`; `ExportResult { OutputPath }`.

- [ ] **Step 1 — RED:** fake runner kiểm tra image `-loop 1`, `-t`, scale/pad/fps/format; concat theo order; audio dùng `apad`, AAC 48k stereo và `-t tổng duration`, không `-shortest`; output `-n`; missing asset/FFmpeg exit ≠ 0 → error.
- [ ] **Step 2 — chạy test**, xác nhận FAIL.
- [ ] **Step 3 — implement export:** probe lại video, recalc starts, tạo `exports/.work/<id>`, normalize từng clip, concat, mux hoặc move no-overwrite, progress theo clip, log lỗi, cleanup work khi thành công.
- [ ] **Step 4 — test**, xác nhận audio ngắn/dài, codec mismatch command, lỗi giữa clip và cancel không tạo output thành công giả.
- [ ] **Step 5 — commit `feat(m4): implement ffmpeg mp4 export`.**

### Task 5: Timeline page — asset picker, edit và preview

**Files:**
- Replace: `CreatorFlow.UI/Components/Pages/Timeline.razor`
- Create: `CreatorFlow.UI/Components/Pages/Timeline.razor.css`

**Interfaces:**
- Consumes: T001/T003; project assets qua `IWorkspaceFiles.ListAsync("assets")`.
- Produces: project selector, video track editor, audio picker, selected clip preview, visual Play all.

- [ ] **Step 1:** thay mockup bằng project selector + asset dropdown; thêm/xóa/move/duration/audio đều autosave.
- [ ] **Step 2:** preview selected clip bằng data URI cap 25MB; image `<img>`, video `<video controls muted>`, audio player riêng; Play all đi qua clip theo duration, không đồng bộ audio nền.
- [ ] **Step 3:** kiểm tra unsupported/large/missing asset và lỗi probe hiển thị rõ; reload project khôi phục timeline.
- [ ] **Step 4 — `npm run build` + build app**, xác nhận 0 error.
- [ ] **Step 5 — commit `feat(m4): add timeline editor and preview ui`.**

### Task 6: Export UI và task recovery/error surface

**Files:**
- Modify: `CreatorFlow.UI/Components/Pages/Timeline.razor`, `Timeline.razor.css`

**Interfaces:**
- Consumes: T004 `FFmpegExportService` + `ExportTask`.

- [ ] **Step 1:** Export button validate timeline, tạo service từ Settings, truyền `Progress<ExportTask>`; disable thao tác nguy hiểm khi đang export.
- [ ] **Step 2:** hiển thị current clip, progress, output path và lỗi; probe lại thay đổi duration thì autosave trước encode; không khóa project selector bằng task cũ.
- [ ] **Step 3 — build + test luồng lỗi giả bằng path FFmpeg sai**, xác nhận timeline không đổi và có thể thử lại.
- [ ] **Step 4 — commit `feat(m4): add export progress and error ui`.**

### Task 7: Acceptance hai MP4 và evidence

**Files:**
- Create: `specs/007-m4-timeline-editor/evidence/`

- [ ] **Step 1:** tạo hai ảnh màu A/B (2s + 3s) bằng FFmpeg; export `no-audio.mp4`; export lại với audio test 2s thành `with-audio.mp4`.
- [ ] **Step 2:** ffprobe xác nhận 5s, 1920×1080, 24fps, H.264; no-audio có 1 stream, with-audio có AAC 48kHz stereo và vẫn 5s.
- [ ] **Step 3:** lấy dữ liệu màu trung bình tại 1s và 4s bằng FFmpeg raw pixel/signalstats; assert A trước B, không lưu screenshot.
- [ ] **Step 4:** lưu `timeline.json`, `no-audio.json`, `with-audio.json`, `export.log`, `frame-order.json` và hai MP4 vào evidence.
- [ ] **Step 5 — commit `test(m4): add real mp4 export evidence`.**

### Task 8: Full verification, OCR Delegate review và convergence

**Files:**
- Modify: `specs/007-m4-timeline-editor/{tasks.md,checklists/requirements.md}`
- Create: `docs/reviews/2026-12-04-m4-ocr-delegate-review.md`

- [ ] **Step 1:** full suite + Vite + build Windows rồi Linux tuần tự; ghi số test và kết quả.
- [ ] **Step 2:** OCR Delegate review toàn bộ diff + focused security review (process args, workspace paths, temp cleanup, cancellation); fix mọi Important bằng regression test.
- [ ] **Step 3:** cập nhật checklist/tasks/ledger; commit source còn lại và review report; xác nhận `git status` sạch.
