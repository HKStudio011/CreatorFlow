# Feature Specification: Linux Desktop Target

**Feature Branch**: `001-linux-gtk4-target`

**Created**: 2026-11-29

**Status**: Draft

**Input**: User description: "tích hợp MAUI GTK4 host và BlazorWebView cho Linux (WebKitGTK6) để thêm target cho linux" — đã thảo luận brainstorming, chốt hướng A (head project riêng), design doc approve ngày 2026-11-29.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Chạy CreatorFlow trên Linux desktop (Priority: P1)

Người dùng Linux khởi động CreatorFlow như một app desktop bình thường: cửa sổ native mở ra, Home page hiển thị đầy đủ với styling giống hệt bản Windows, và demo thông tin nền tảng cho biết app đang chạy trên Linux.

**Why this priority**: Đây chính là feature — target Linux không chạy được thì không có giá trị gì.

**Independent Test**: Trên Linux (WSL2 + WSLg hoặc Ubuntu), chạy app từ source → cửa sổ hiện, Home page render đúng → đạt.

**Acceptance Scenarios**:

1. **Given** Linux desktop đã cài đủ thành phần hệ thống cần thiết, **When** người dùng khởi động app, **Then** cửa sổ app native mở ra mà không crash hay treo.
2. **Given** cửa sổ đã mở, **When** Home page tải xong, **Then** nội dung hiển thị đầy đủ, styling áp dụng đúng (giao diện giống Windows), demo nền tảng hiển thị đúng Linux và cơ chế render nội bộ.
3. **Given** app đang chạy, **When** người dùng điều hướng giữa các trang, **Then** navigation hoạt động như trên Windows.
4. **Given** cửa sổ đang mở, **When** người dùng resize cửa sổ, **Then** nội dung reflow đúng, không vỡ layout.

---

### User Story 2 - Không phá vỡ các nền tảng hiện có (Priority: P2)

Sau khi thêm target Linux, bản Windows (và các target khác) vẫn build và chạy y như trước.

**Why this priority**: Đa nền tảng là tài sản hiện có — regression sẽ phá feature đang chạy tốt.

**Independent Test**: Build + chạy app Windows sau thay đổi → hành vi không đổi; toàn bộ test hiện có pass.

**Acceptance Scenarios**:

1. **Given** codebase đã có target Linux, **When** build app Windows, **Then** 0 error.
2. **Given** test suite hiện có, **When** chạy toàn bộ, **Then** tất cả pass, kể cả test mới cho nhận diện Linux.

---

### User Story 3 - Developer verify được trên Linux theo tài liệu (Priority: P3)

Developer (hoặc agent) làm theo AGENTS.md để build và chạy app trên Linux mà không cần bước nào ngoài tài liệu; kết quả verify có bằng chứng screenshot.

**Why this priority**: Quy trình hoàn thành của dự án yêu cầu "đã kiểm thử" — tài liệu sai hoặc thiếu thì feature không đóng được.

**Independent Test**: Làm theo AGENTS.md từ checkout sạch → app chạy, screenshot lấy được.

**Acceptance Scenarios**:

1. **Given** checkout sạch và môi trường Linux đã setup, **When** chạy theo đúng lệnh trong AGENTS.md, **Then** app lên được.
2. **Given** app đang chạy trên Linux, **When** chụp screenshot, **Then** thấy cửa sổ Home page render đúng (bằng chứng cho US1).

---

### Edge Cases

- Thiếu thành phần hệ thống của Linux (thư viện giao diện/webview) → app fail-fast với lỗi rõ ràng, không treo im lặng.
- Máy không có GPU acceleration → app vẫn render được bằng software rendering.
- WSLg không hiển thị được cửa sổ từ session agent → chuyển môi trường dự phòng (Ubuntu qua SSH) thay vì bỏ verify.
- Công nghệ nền tảng cho Linux còn non trẻ, có thể thay đổi giữa các bản → phiên bản được khóa; nâng cấp bắt buộc verify lại toàn bộ.
- Tích hợp với app không chạy được dù môi trường đã tốt (môi trường chuẩn render được nhưng app không) → dừng theo ngưỡng đã thỏa thuận, chủ dự án quyết định chuyển phương án thay thế.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: System MUST cung cấp target chạy CreatorFlow trên Linux desktop — app native, không phải remote hay trình duyệt thường.
- **FR-002**: Trên Linux, toàn bộ UI dùng chung (trang, styling, assets) MUST hiển thị giống hệt các desktop target hiện có.
- **FR-003**: Nhận diện nền tảng MUST báo đúng Linux để app hiển thị thông tin đúng: đang chạy trên Linux, giao diện render nội bộ trong app (không dùng chế độ render web).
- **FR-004**: Các target hiện có (Windows, Android, iOS, Mac Catalyst) MUST không bị thay đổi hành vi.
- **FR-005**: Tài liệu developer (AGENTS.md) MUST chứa lệnh build, run và verify cho Linux — đã được kiểm chứng chạy thật.
- **FR-006**: App MUST chạy được cả khi máy không có GPU acceleration (software rendering fallback).
- **FR-007**: Bằng chứng hoàn thành cho Linux MUST gồm screenshot cửa sổ app thật đang hiển thị Home page đúng — log không thay thế được screenshot.

### Key Entities

*(Không có — feature không quản lý dữ liệu mới.)*

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: Từ checkout sạch trên máy đã có .NET SDK, developer setup + chạy được app hiển thị Home page trên Linux trong tối đa 10 phút theo tài liệu.
- **SC-002**: 100% test suite pass sau khi thêm target Linux (bao gồm test mới cho nhận diện nền tảng Linux).
- **SC-003**: Hành vi app Windows trước/sau thay đổi không đổi — smoke test: launch thành công, Home page render đúng.
- **SC-004**: 100% acceptance scenarios của US1 đạt trên môi trường Linux thật, kèm screenshot evidence.
- **SC-005**: Một developer (hoặc agent) fresh follow AGENTS.md thành công mà không cần hỏi lại — 0 bước ngoài tài liệu.

## Assumptions

- Distro ưu tiên verify: Debian-family (Kali trên WSL2 + WSLg, Ubuntu); các distro khác best-effort, không phải gate hoàn thành.
- V1 chạy từ source; packaging (deb/flatpak/AppImage) nằm ngoài scope.
- Chuyển sang phương án thay thế (host khác) chỉ xảy ra khi đạt ngưỡng thất bại đã thỏa thuận — môi trường chuẩn render được nhưng app mình không render sau tối đa 2 lần fix — và cần chủ dự án phê duyệt; không tự ý chuyển.
- Host page dùng chung một nguồn với bản Windows (không nhân bản để tránh drift).
- Verification Linux do agent thực hiện trên WSL (được phép cài thành phần trong WSL, không reboot máy); WSL không dùng được từ session agent thì dự phòng Ubuntu qua SSH.
- Backend/platform công nghệ cho Linux giai đoạn này là experimental — chấp nhận cho v1 developer-run, không cam kết production SLA.
