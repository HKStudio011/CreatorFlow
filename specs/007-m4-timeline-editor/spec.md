# Feature Specification: M4 — Timeline Editor & MP4 Export

**Feature Branch**: `007-m4-timeline-editor`

**Created**: 2026-12-04

**Status**: Approved 2026-12-04

**Input**: Roadmap `docs/superpowers/specs/2026-12-01-creatorflow-personal-design.md` §5.6 + user decision chọn hướng **A — Normalize + concat**.

## Intent & Why

Hoàn thiện workflow `workspace → canvas → agent → media → timeline → export MP4`: user biến các ảnh/video đã có trong project thành một phim MP4 đúng thứ tự, có hoặc không có audio, và timeline vẫn được giữ khi mở lại project.

## Goals

- Một video track chứa các shot ảnh/video theo thứ tự; một audio track nền.
- Thêm, xóa, đổi vị trí clip; chỉnh duration cho image clip.
- Autosave `timeline.json` sau mỗi thay đổi.
- Preview tuần tự cơ bản, không yêu cầu scrubbing chính xác frame.
- Export MP4 1080p, 24fps, H.264 + AAC; output vào `exports/`.
- Export thật có progress và lỗi môi trường/input rõ ràng.

## Non-goals / Anti-goals

- Không nhiều video track, transition, subtitle editor, color grading hay audio mixing nhiều lớp.
- Không trim/cut trong video clip, đổi tốc độ, reverse, keyframe hoặc timeline scrubbing chính xác frame.
- Không làm player preview phức tạp bằng FFmpeg; preview HTML5 là đủ cho v1.
- Preview là visual sequence, mute audio gốc và không cam kết đồng bộ audio nền như output; audio nền có player riêng.
- Không để export âm thầm ghi đè file nguồn hoặc MP4 cũ.

## Approaches đã cân nhắc

### A — Normalize từng clip rồi concat (đã chọn)

Từng image/video clip được chuẩn hóa thành segment cùng profile, concat theo `order`, sau đó mux audio nếu có. Tốn file tạm nhưng ổn định với input lệch codec/kích thước, dễ báo progress theo clip và cô lập lỗi.

### B — Một `filter_complex` duy nhất

Ít file tạm hơn nhưng command phức tạp, khó debug và báo progress khi trộn ảnh/video khác định dạng. Không chọn cho acceptance v1.

**Lý do chọn A**: ưu tiên export đúng thứ tự và hành vi dự đoán được với ảnh Qwen, video có sẵn và audio tùy chọn.

## Design Decisions

- Video clips nối liền nhau từ thời điểm 0 theo `order`; `start` được tính lại từ duration các clip trước, không có gap trong v1.
- Image clip mặc định **4.0 giây**, có thể đổi trong khoảng **0.1–60 giây**. Video clip dùng toàn bộ duration nguồn.
- Duration video được probe khi thêm clip; nếu FFprobe không đọc được, video đó không được thêm và app báo lỗi rõ (image/audio vẫn dùng được). Probe lại trước export để loại duration cũ khi source thay đổi, cập nhật timeline trước khi encode.
- Định dạng được hỗ trợ: image `png/jpg/jpeg/webp/bmp`; video `mp4/webm/mov/mkv`; audio `mp3/wav/ogg/m4a/flac`. Extension khác không xuất hiện trong picker và bị reject khi validate.
- Export profile: **1920×1080, 24fps, H.264/yuv420p**; giữ tỷ lệ, fit trong khung và thêm black bars khi cần.
- Audio track tối đa một clip, bắt đầu từ 0. Audio dài hơn bị cắt; audio ngắn hơn được pad silence để **không bao giờ làm ngắn video**. Audio export = **AAC, 48kHz, stereo**.
- Asset picker đọc trực tiếp `assets/` của project; output generation đã là asset nên không cần một kênh nhập riêng.
- FFmpeg/FFprobe lấy từ `PATH` mặc định, có thể cấu hình đường dẫn riêng trong Settings.
- Preview đọc asset theo cap **25MB** như canvas; file lớn vẫn export được nhưng hiển thị thông báo thay vì nạp preview vào bộ nhớ.
- Preview tuần tự chỉ hiển thị hình và mute audio gốc của video. Audio track có player riêng; không mô phỏng đồng bộ A/V của file export.
- Evidence **không screenshot**: unit/integration tests, MP4 thật, `timeline.json`, ffprobe JSON, log export và kiểm tra màu frame theo thời gian để xác nhận thứ tự.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Dựng và khôi phục timeline (Priority: P1)

User chọn project, thêm ảnh/video từ `assets/`, đổi thứ tự và duration ảnh, xóa clip sai; timeline tự lưu và hiển thị đúng khi mở lại project.

**Why this priority**: Timeline là nguồn sự thật của export; mất hoặc sai thứ tự clip làm MP4 sai.

**Independent Test**: Tạo timeline hai ảnh A/B, đổi thành B/A và duration B = 5s; mở lại project → đúng B/A và 5s.

**Acceptance Scenarios**:

1. **Given** project có image/video assets, **When** user thêm asset, **Then** video track hiển thị clip mới ở cuối và `timeline.json` được cập nhật.
2. **Given** hai clip A/B, **When** user đổi thứ tự thành B/A, **Then** order/start được tính lại và lưu đúng.
3. **Given** timeline đã chỉnh, **When** mở lại project, **Then** clip, order, duration và audio track được khôi phục nguyên trạng.
4. **Given** một asset được dùng hai lần, **When** xóa một instance, **Then** instance kia và file asset vẫn giữ nguyên.

---

### User Story 2 - Export MP4 đúng thứ tự (Priority: P1)

User bấm Export MP4 với tối thiểu hai shot; app normalize từng shot, ghép theo order và tạo file MP4 mới trong `exports/`.

**Why this priority**: Đây là output bắt buộc của v1.

**Independent Test**: Hai image clip có màu khác nhau, duration 2s + 3s → MP4 5s; kiểm tra frame đầu/cuối đúng màu tương ứng.

**Acceptance Scenarios**:

1. **Given** hai image clip A/B theo order A → B, **When** export, **Then** file MP4 H.264 tồn tại, duration = tổng duration và frame A xuất hiện trước frame B.
2. **Given** các input khác kích thước/codec, **When** export, **Then** tất cả được normalize về 1080p24 mà không làm hỏng aspect ratio.
3. **Given** timeline rỗng hoặc asset bị xóa, **When** export, **Then** app báo lỗi trước khi chạy FFmpeg và không tạo output giả.
4. **Given** đã có file export cùng tên, **When** export, **Then** app chọn tên mới và không ghi đè file cũ.

---

### User Story 3 - Thêm audio nền (Priority: P2)

User chọn một audio asset, export và nhận MP4 có video + audio, với duration video không đổi.

**Why this priority**: Audio là phần bắt buộc tối thiểu của phim ghép shot trong v1.

**Independent Test**: Video 5s với audio 2s → MP4 vẫn 5s, có audio stream; audio 8s → MP4 vẫn 5s.

**Acceptance Scenarios**:

1. **Given** timeline có audio, **When** export, **Then** MP4 chứa video H.264 và audio AAC 48kHz stereo.
2. **Given** audio ngắn hoặc dài hơn video, **When** export, **Then** audio được pad/cắt nhưng duration video giữ đúng tổng clips.
3. **Given** user xóa audio khỏi track, **When** export, **Then** MP4 không có audio stream.

---

### User Story 4 - Preview và theo dõi export (Priority: P2)

User chọn một clip để xem preview, phát tuần tự các shot, và theo dõi clip đang export cùng trạng thái hoàn tất/lỗi.

**Why this priority**: User cần kiểm tra input và hiểu export đang chạy thay vì chờ không rõ trạng thái.

**Independent Test**: Chọn clip → preview đúng asset; export hai clip → progress đi qua clip 1/2 và 2/2 rồi hiển thị output path.

**Acceptance Scenarios**:

1. **Given** clip có asset preview được, **When** chọn clip, **Then** player hiển thị đúng ảnh/video.
2. **Given** export đang chạy, **When** từng clip hoàn tất, **Then** progress và tên clip hiện tại được cập nhật.
3. **Given** FFmpeg không tồn tại hoặc trả lỗi, **When** export, **Then** app báo nguyên nhân và giữ timeline để user thử lại.
4. **Given** asset lớn hơn 25MB, **When** chọn preview, **Then** app báo giới hạn preview nhưng không chặn export.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Timeline lưu trong `timeline.json`, gồm video clips (`id`, `assetPath`, `duration`, `order`, `start`) và tối đa một audio clip; autosave atomic.
- **FR-002**: Thêm/xóa/move up/move down; duration ảnh hợp lệ 0.1–60s; mỗi clip instance có id riêng; video được probe khi thêm và probe lại trước export.
- **FR-003**: Asset picker chỉ hiển thị image `png/jpg/jpeg/webp/bmp`, video `mp4/webm/mov/mkv`, audio `mp3/wav/ogg/m4a/flac`; path luôn đi qua workspace guard.
- **FR-004**: Export normalize từng clip theo profile đã chốt, concat theo `order`, mux audio tùy chọn, output `exports/<timestamp>.mp4` không ghi đè; duration video được probe lại trước khi encode.
- **FR-005**: Export có trạng thái pending/running/done/error, clip hiện tại, progress và log; lỗi không làm mất timeline.
- **FR-006**: Preview ảnh/video/audio phù hợp; cap 25MB; visual sequence mute audio gốc, audio track có player riêng, không cam kết đồng bộ A/V như output.
- **FR-007**: Cấu hình FFmpeg/FFprobe path trong Settings; mặc định tìm `ffmpeg`/`ffprobe` trong `PATH`.
- **FR-008**: Evidence gồm hai MP4 thật (không audio + có audio), ffprobe JSON, timeline JSON, log và kiểm tra thứ tự frame bằng dữ liệu màu, không screenshot.

### Key Entities

- **TimelineDocument**: video clips, audio clip, version/metadata cần thiết.
- **TimelineClip**: `id`, `assetPath`, `duration`, `order`, `start`; kind suy ra từ extension asset.
- **ExportTask**: `id`, `status`, `currentClip`, `progress`, `outputPath`, `errorMessage`, timestamps.
- **ExportProfile**: 1920×1080, 24fps, H.264/yuv420p, AAC 48kHz stereo.

## Success Criteria *(mandatory)*

- **SC-001**: Toàn bộ test cũ + mới pass, gồm round-trip timeline, reorder/start, validation và export process failures.
- **SC-002**: Hai shot xuất được MP4 đúng duration và thứ tự màu; file mở được bằng FFprobe.
- **SC-003**: Export có audio chứa AAC 48kHz stereo; export không audio không chứa audio stream.
- **SC-004**: Mở lại project khôi phục đúng `timeline.json`; build Windows/Linux 0 error.
- **SC-005**: Evidence đầy đủ theo FR-008 và OCR Delegate review/security review không còn Important mở.

## Builder Check Resolutions

- **Video duration**: probe khi thêm và probe lại trước export; không dùng duration giả khi probe lỗi. Đây là quyết định kỹ thuật của builder để giữ `start` và tổng duration nhất quán.
- **Format allowlist**: dùng danh sách extension trong FR-003, thống nhất picker/validation/preview/export.
- **Preview**: visual sequence + audio player riêng; giữ preview HTML5 đơn giản đúng non-goal, không xây bộ đồng bộ A/V riêng.

## Assumptions & Constraints

- User đã cài FFmpeg/FFprobe 9.0.1 trong `PATH`; app không tự tải binary.
- Video source dùng toàn bộ duration; trim là non-goal v1.
- Mọi thao tác file/process giữ trong project trừ việc đọc binary FFmpeg và assets do user chọn qua workspace.
- Docs/plan tiếng Việt; code identifiers tiếng Anh + XML doc comments; Core không reference MAUI/ASP.NET.
