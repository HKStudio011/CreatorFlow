# Run Notes — M0 Workspace (evidence, không screenshot)

**Ngày:** 2026-12-01 | **Branch:** `003-m0-workspace-project`

## Kiểm chứng tự động

| Việc | Kết quả |
|---|---|
| `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj` | **29/29 pass** (7 cũ + 22 mới) — xem `test-results.txt` |
| `dotnet build CreatorFlow.App -f net10.0-windows10.0.19041.0` | 0 error / 0 warning |
| `dotnet build CreatorFlow.App.Linux` | 0 error / 0 warning |
| `npm run build` (vite) | thành công (main.js, styles.css mới) |

## Acceptance map

| AC | Bằng chứng |
|---|---|
| US2.1 atomic write không sót file tạm | `Write_Atomic_LeavesNoTempFiles_AndContentMatches` |
| US2.2 exclusive create giữ nội dung cũ | `Write_Exclusive_FailsWhenExists_AndKeepsOldContent` |
| US2.3 path guard chặn `..`/absolute | `Write_PathGuard_RejectsDotDotAndAbsolute` |
| US2.4 rename không ghi đè | `Rename_ExistingTarget_Fails_WithoutOverwriting` |
| US1.1 tạo project + canvas.json hợp lệ | `CreateProject_CreatesDirectoryAndValidCanvasJson` |
| US1.2 danh sách + mở project | `ListProjects_ContainsCreatedProject_AndOpenReturnsFiles` |
| US1.3 tên không hợp lệ → lỗi | `CreateProject_InvalidName_Throws` (10 case) |
| US3.1 settings roundtrip | `SaveThenLoad_RoundtripsValues` |
| US3.2 full overwrite | `Save_OverwritesWholeFile_NoTempLeftovers` |
| US3.3 JSON hỏng → lỗi rõ | `Load_BrokenJson_ThrowsJsonException` |

## UI (user xác nhận — không chụp hình)

- Trang **`/projects`** trong app Windows: input tên + nút **Tạo project**, danh sách project, chọn project → file tree (vào thư mục/lên cấp).
- DI `ProjectStore` + `AppSettings` đã đăng ký cả 2 host (`CreatorFlow.App`, `CreatorFlow.App.Linux`).
- Workspace root: `%AppData%/CreatorFlow/workspaces`; settings: `%AppData%/CreatorFlow/settings.json`.

## Ghi chú

- Có một phiên trước cùng làm M0 (specs/002 + UI cũ) — user restore và chốt giữ bản hiện tại; cleanup đã commit (`c4e55e1`).
- Evidence theo rule user 2026-12-01: **không screenshot**, dùng test + artifact + xác nhận của user.
