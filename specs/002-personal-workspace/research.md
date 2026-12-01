# Research: Personal Workspace (M0)

**Feature**: 002-personal-workspace | **Date**: 2026-12-01

## R1 — Atomic write pattern

- **Decision**: ghi vào `<name>.tmp-<guid>` cùng thư mục → `File.Move(tmp, target, overwrite: true)` (replace atomic trên cùng volume). Exclusive create: `FileMode.CreateNew` (throw nếu tồn tại) — không "check rồi ghi".
- **Rationale**: replace trên cùng volume là atomic trên NTFS/ext4; CreateNew là atomic primitive của OS (không TOCTOU).
- **Alternatives**: ghi trực tiếp (nửa file khi crash — loại); lock file (phức tạp không cần cho single-process).

## R2 — Path guard

- **Decision**: reject path rooted, chứa `..`, hoặc full-path sau khi combine **không nằm dưới workspace root** (so sánh bằng `Path.GetFullPath` + prefix check với trailing separator, case-insensitive trên Windows).
- **Rationale**: chặn cả `../` lẫn absolute path; đơn giản, test được. Symlink: resolve link target khi tồn tại (best-effort; v1 chấp nhận containment trên full path, symlink tạo bởi user ngoài app).
- **Alternatives**: chỉ chặn `..` (không đủ — absolute path lọt); sandbox ACL (quá mức cho app cá nhân).

## R3 — Root workspace

- **Decision**: `WorkspacePaths.ResolveRoot()` — dev: `data/workspaces` dưới app root (thư mục chứa solution); packaged: `%AppData%/CreatorFlow/workspaces`. Cho phép override bằng env `CREATORFLOW_WORKSPACES` (test + user tự chọn).
- **Rationale**: dev dễ nhìn thấy dữ liệu; packaged không ghi vào thư mục cài đặt.
- **Alternatives**: luôn `%AppData%` (dev khó debug); theo `Process.cwd` (không ổn định khi launch từ nơi khác).

## R4 — Settings

- **Decision**: `SettingsService` singleton trong DI, file `settings.json` **cùng cấp workspaces root** (`<root>/settings.json`? — không: app-level settings nằm ở `<approot>/data/settings.json` dev / `%AppData%/CreatorFlow/settings.json` packaged). Full overwrite, `System.Text.Json` với `JsonSerializerOptions { WriteIndented = true }`.
- **Rationale**: tách app settings khỏi project (project có settings riêng ở phase sau nếu cần).
- **Corrupt handling**: đọc lỗi → log + trả default + giữ file hỏng thành `.corrupt-<timestamp>` (không ghi đè mù).

## R5 — Model AppSettings cho M0

- **Decision**: `AppSettings { string Language = "vi"; List<ProviderConfig> Providers = []; }` với `ProviderConfig { string Id; string Kind; string BaseUrl; string? ApiKey; }` (Kind: `openai-compatible`, `comfyui` — dùng ở M2/M3).
- **Rationale**: đủ cho phase sau mà không phải đổi schema; M0 chỉ cần roundtrip.
- **Alternatives**: dictionary mở (`z.record`) — linh hoạt nhưng mất type-safety; class mạnh cho từng provider — sớm quá, thêm khi cần.

## R6 — UI tối thiểu

- **Decision**: `WorkspaceHome` (route `/` thay Home hiện tại? — **không**: thêm route `/workspace` làm trang workspace, giữ `/` demo hiện có để không phá smoke cũ) + `ProjectFiles` (route `/workspace/{name}`).
- **Rationale**: M0 không đụng trang Home/PlatformInfo demo đang dùng verify; workspace là trang mới, M1 mới quyết định trang chủ.
- **DI**: `WorkspaceService` + `SettingsService` singleton; `IWorkspaceFiles` tạo per-project (không đăng ký singleton vì root đổi theo project).

## R7 — Test strategy

- Temp dir per test (xunit fixture `IDisposable` dọn sau); Unicode + tên dài + path guard cases; atomic = sau khi ghi, không tồn tại file `.tmp-*` sót lại + nội dung đích đúng.
- Evidence cuối feature: app Windows tạo/mở project + file tree (screenshot).
