# Contract: Workspace Files & Settings (M0)

**Feature**: 002-personal-workspace | **Date**: 2026-12-01

## C1 — Mọi file IO của các module/phase sau PHẢI qua `IWorkspaceFiles`

Không module nào tự mở `File.*`/`FileStream` trực tiếp cho dữ liệu trong workspace (ngoại lệ: chính implementation `WorkspaceFiles` và `SettingsService`). Review vi phạm = fail.

## C2 — Atomic & exclusive

- Ghi file = tmp + rename trên cùng volume; sau khi ghi không còn file `.tmp-*` sót lại.
- Exclusive create dùng `CreateNew` (OS-level, không check-then-write).
- Pass criteria: test `WorkspaceFilesTests` chứng minh cả hai.

## C3 — Path guard

- Reject: `..`, rooted path (`C:\`, `/`, `\\`), full-path sau combine nằm ngoài root.
- Pass criteria: test guard cho từng dạng input.

## C4 — Settings full-overwrite + safe read

- Save = ghi toàn bộ `settings.json` (không merge từng field).
- Load khi file hỏng: trả default + rename file hỏng `.corrupt-<timestamp>`, không crash, không ghi đè mù.

## C5 — Tên project

- Validate theo data-model; trùng tên = lỗi, không ghi đè dữ liệu cũ.
- Unicode tiếng Việt hợp lệ nếu FS cho phép.

## C6 — UI contract

- `/workspace`: list + tạo project (không sửa `/` demo PlatformInfo).
- `/workspace/{name}`: file tree 1 cấp (mở rộng được), xem text, tạo file/thư mục, đổi tên, xóa (xóa có confirm).
- Mọi thao tác đi qua `WorkspaceService`/`IWorkspaceFiles` — UI không tự gọi `System.IO`.

## C7 — DI

- `WorkspaceService`, `SettingsService` = singleton trong cả `CreatorFlow.App` và `CreatorFlow.App.Linux`.
- `IWorkspaceFiles` tạo per-project qua `CreateProject`/`OpenProject` (không đăng ký DI trực tiếp).
