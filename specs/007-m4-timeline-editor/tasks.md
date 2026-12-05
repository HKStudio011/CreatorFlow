# Tasks: M4 — Timeline Editor & MP4 Export

**Input**: [spec.md](./spec.md), [plan.md](./plan.md)

**Tests**: TDD từng task; evidence **không screenshot** — MP4 + ffprobe JSON + timeline JSON + export log + frame color data.

## Phase 1: Timeline Core và media probing

- [x] **T001 Timeline model + store** — `TimelineDocument`, `TimelineClip`, `TimelineStore`, media allowlist; add/remove/move/duration/audio, autosave atomic `timeline.json`, recalc `start`; tests round-trip/order/validation/path.
- [x] **T002 Process runner + FFprobe** — `IProcessRunner`, `IMediaProbe`, `FfprobeMediaProbe`; args không shell, cancel kill tree, parse duration an toàn; thêm `FFmpegPath`/`FFprobePath` vào settings.
- [x] **T003 TimelineEditor + Settings UI** — `AddAssetAsync` cho ảnh 4s/video probe/audio replace; document không đổi khi lỗi; Settings nhập và lưu binary paths.

**Checkpoint**: dựng được timeline và probe duration bằng test + FFprobe thật.

## Phase 2: Export và UI

- [x] **T004 FFmpegExportService** — probe lại video, normalize 1080p24, concat order, mux AAC 48k stereo + `apad`, `-n`, progress/log/error/cancel; fake runner tests cho args và failure.
- [x] **T005 Timeline.razor** — project/asset picker, edit/autosave, selected preview cap 25MB, visual Play all + audio player riêng; Studio Dark responsive.
- [x] **T006 Export UI** — progress/current clip/output/error, disable thao tác khi chạy, lỗi FFmpeg không làm mất timeline và có thể retry.

**Checkpoint**: UI dựng timeline, preview và export qua Core service.

## Phase 3: Acceptance và convergence

- [x] **T007 Hai MP4 evidence** — hai màu A/B 2s + 3s; export không audio và có audio; ffprobe 5s/1080p24/H264/AAC; kiểm tra màu frame tại 1s và 4s; lưu đủ artifacts vào `evidence/`.
- [x] **T008 Verify + review + commit** — full suite, Vite, build Windows/Linux tuần tự; OCR Delegate + focused security review; fix Important, cập nhật checklist/ledger, working tree sạch.
  - **PASS 2026-12-05:** 172/172 tests, npm + Windows/Linux builds 0/0; M4-SEC-01 fixed tại `2d59a3c`, scoped re-review ADDRESSED; không còn Important mở.

## Dependencies

- T001 → T002 → T003 → T004 → T005 → T006 → T007 → T008.
- Có thể song song hóa CSS với test Core, nhưng không đổi interface ngoài `plan.md`.

## Notes

- Không thêm video trimming, multi-video-track, transition, subtitle hay A/V preview sync.
- FFmpeg/FFprobe 9.0.1 đã có trong `PATH`.
- Plan chi tiết và interface bắt buộc: [plan.md](./plan.md).
