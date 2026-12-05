# OCR Delegate Review — M4 Timeline Editor & MP4 Export

**Ngày:** 2026-12-05  
**Source review:** `73d2a60..2d59a3c`  
**Chế độ:** focused source review + independent whole-branch review + scoped fix re-review. Không chạy exploit probe và không mở rộng thành full security audit toàn repo.

## 1. Verification mới chạy

Các lệnh được chạy tuần tự, frontend trước tiên và hai .NET build không chạy song song.

| Bước | Working directory / command | Kết quả |
|---|---|---|
| Frontend | `CreatorFlow.UI/vite-project`: `npm run build` | **PASS**, exit 0; TypeScript + Vite 8.4.1, 4 modules; emit `main.js` 79.07 kB và `styles.css` 11.96 kB. |
| Full xUnit | Repo root: `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj` | **PASS: 170/170**, failed 0, skipped 0; duration 5.587 s. Có analyzer warnings `CS8425`, `xUnit1051`, `xUnit1031`, không có test failure. |
| Windows app | Repo root: `dotnet build CreatorFlow.App/CreatorFlow.App.csproj -f net10.0-windows10.0.19041.0` | **PASS**, 0 warnings / 0 errors; 8.71 s. |
| Linux head | Repo root: `dotnet build CreatorFlow.App.Linux/CreatorFlow.App.Linux.csproj` | **PASS**, 0 warnings / 0 errors; 3.37 s. |

`git diff --check 73d2a60..HEAD`: **PASS**, không có output/whitespace error.

## 2. Acceptance evidence đã có

Phần này tóm tắt artifact và kết quả independent verifier của Task 7; Task 8 không phát lại MP4 và không thay thế independent whole-branch review sắp tới.

- `timeline.json`: A=`assets/a-red.png` 2 s, order 0/start 0; B=`assets/b-blue.png` 3 s, order 1/start 2; audio nền là WAV 2 s.
- `no-audio.mp4`: 5.000000 s, 1920×1080, 24 fps, H.264 High/yuv420p, 120 frames, đúng **một video stream**, không có audio stream.
- `with-audio.mp4`: cùng video profile/duration; có **AAC LC 48 kHz, stereo**, audio stream 5.000000 s. WAV 2 s được pad thành 5 s bằng `apad` + `-t 5`, không dùng `-shortest`.
- `frame-order.json`: cả hai MP4 tại 1 s đo `[252,2,2]` (A/red), tại 4 s đo `[0,0,250]` (B/blue); max channel error lần lượt 3 và 5, tolerance 8; tất cả PASS. Phương pháp decode một frame về 1×1 RGB vào memory, không lưu screenshot/frame image.
- `export.log`: FFmpeg/FFprobe 9.0.1; kết thúc `ACCEPTANCE RESULT: PASS` lúc `2026-12-04T22:14:57.4698413Z`.
- Independent verifier của Task 7 báo `INDEPENDENT TASK 7 VERIFICATION PASS`; chi tiết tại `.superpowers/sdd/plan/task-7-report.md` và `task-7-independent-verify-final.log`.

## 3. Focused security review

### Process creation / arguments

- `FfprobeMediaProbe` và `FFmpegExportService` điền từng argument bằng `ProcessStartInfo.ArgumentList`; `ProcessRunner` ép `UseShellExecute=false`, redirect cả stdout/stderr. Không thấy command-string injection qua asset path.
- Filter video là constant; concat file chỉ chứa tên segment do app sinh (`segment-0000.mp4`, …), không đưa asset path vào concat script.
- FFmpeg/FFprobe path là cấu hình executable có chủ đích của user, không phải dữ liệu asset. Không có shell wrapper trong production path.

### Workspace / reparse-point guards — **có finding M4-SEC-01**

- `WorkspacePaths.ResolveWithin` chặn rooted path, segment `..` và escape sau canonicalization.
- `WorkspaceFiles.Resolve` và export `ResolveWorkspacePath` có reparse-point walk. Export resolve asset/output/work path qua guard này trước khi gọi FFmpeg; test export có case junction.
- Tuy nhiên đường **AddAssetAsync cho video** chỉ dùng lexical guard rồi gọi FFprobe, không đi qua reparse-point guard. Chi tiết ở finding bên dưới.

### Temp/output publication và no-overwrite

- Segment/joined/muxed file nằm trong `exports/.work/<new GUID>/`; output chỉ được publish sau khi mọi process thành công bằng `RenameAsync` từ work directory sang `exports/<timestamp>.mp4`.
- Mọi FFmpeg write command có `-n`; `ChooseOutputPath` thêm suffix khi path đã tồn tại; `WorkspaceFiles.RenameAsync` dùng `File.Move(..., overwrite:false)` nên racing create cũng không bị ghi đè.
- Failure/cancellation không set `OutputPath` và không đổi tên partial MP4 thành success output. Work directory được giữ kèm log khi lỗi; cleanup thành công là best-effort và không làm mất output đã publish.
- Test bao phủ second export không ghi đè, partial output khi FFmpeg fail, missing/empty input, cancel và failure giữa các clip.

### Cancellation và stale callbacks

- `ProcessRunner` đăng ký kill process tree khi cancel và chờ process/stdout/stderr bằng cancellation token. Export kiểm tra token giữa preparation, từng clip và ngay trước publication.
- Dispose UI cancel linked export token; progress callback kiểm tra `finished`, export attempt, project generation và document identity. Success path tự dựng trạng thái `done` từ `ExportResult`, nên posted progress đến trễ không ghi đè kết quả.
- Preview/audio preview dùng generation riêng; project change/dispose làm stale read không được apply. Playback chỉ clear state nếu vẫn sở hữu CTS hiện tại.
- **Test gap đã biết, không nâng thành finding mới:** ledger Task 6 ghi nhận chưa có durable UI regression test cho stale callback/save rollback của `AutosaveExportProbe`. Callback này capture document/store của attempt cũ; project/edit controls bị khóa trong export và Dispose cancel process. Cần test race khi callback autosave đã dispatch sát thời điểm Dispose để xác nhận không ghi đè edit của instance mới.

## 4. Finding đã xử lý

### M4-SEC-01 — Important: Add-video probe bỏ qua reparse-point containment

**Trạng thái:** **ADDRESSED** tại commit `2d59a3c`; independent whole-branch review xác nhận finding, scoped re-review xác nhận đã đóng và không có breakage mới.

**Source trace:**

1. `CreatorFlow.Core/Timeline/TimelineEditor.cs:32-39`: nhánh video gọi `_store.ResolveAssetPath(assetPath)` rồi truyền absolute path trực tiếp cho `_probe.GetDurationAsync(...)`.
2. `CreatorFlow.Core/Timeline/TimelineStore.cs:144-145`: `ResolveAssetPath` chỉ gọi `WorkspacePaths.ResolveWithin(...)`.
3. `CreatorFlow.Core/Workspace/WorkspacePaths.cs:35-65`: guard này chặn rooted/`..`/escape nhưng không kiểm tra `FileAttributes.ReparsePoint`.
4. Guard có sẵn tại `CreatorFlow.Core/Workspace/WorkspaceFiles.cs:30-34,51-72` không được gọi trên đường probe này. Đối chiếu export đã có walk riêng tại `FFmpegExportService.cs:257-279`.

**Boundary và hậu quả:** một project/workspace chứa file symlink (hoặc path qua reparse point) có extension video hợp lệ vẫn qua được lexical guard. FFprobe sau đó nhận và mở target ngoài project trước khi export có cơ hội reject. Điều này vi phạm invariant đã ghi trong `plan.md`: symlink không được phép làm app đọc ngoài project. Tối thiểu duration của file ngoài có thể được đưa vào timeline; không suy rộng thành arbitrary file-content exfiltration.

**Điều kiện:** attacker/đầu vào ít tin cậy phải tạo được reparse point trong workspace và biết target ngoài; đây không phải remote unauthenticated execution. Đánh giá “Important” theo mức review của plan vì nó bypass containment control được spec yêu cầu, không phải khẳng định severity toàn hệ thống.

**Fix đã áp dụng:** shared helper trong `WorkspacePaths` thực hiện lexical resolution + leaf-to-root reparse walk; `TimelineStore.ResolveAssetPath` dùng helper này trước `IMediaProbe.GetDurationAsync` và `AddVideo`. Guard chạy trước cả probe lẫn document mutation.

**Regression evidence:** direct file symlink và Windows junction-directory đều chạy, **không skip**; cả hai throw `ArgumentException`, `ProbedPaths` rỗng, document không đổi. RED đúng 2 test mới (`No exception was thrown`), focused GREEN **7/7**, full suite **172/172**. npm build và Windows/Linux builds tuần tự đều **0 warnings / 0 errors**.

## 5. Kết luận

- Verification ban đầu: **frontend PASS, 170/170 tests PASS, Windows build PASS, Linux head build PASS**.
- Sau security fix: **172/172 tests PASS**, npm build và Windows/Linux builds đều **0 warnings / 0 errors**.
- Acceptance MP4: artifact và independent verification Task 7 đều PASS; thứ tự frame red → blue được xác nhận bằng raw RGB.
- **M4-SEC-01: ADDRESSED.** Independent scoped re-review kết luận không có Critical/Important breakage mới; các deferred minor khác được whole-branch review xác nhận không chặn merge.
- **Không còn Important mở.** SC-005 được đáp ứng trong phạm vi focused review này; không phải full security audit toàn repo.
