# Quickstart — Validate Personal Workspace (M0)

**Feature**: 002-personal-workspace | **Date**: 2026-12-01

## B1 — Test Core

```powershell
dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj
```

- **Expected**: toàn bộ pass (cũ 7 + mới Workspace/Settings), gồm: atomic write, exclusive create, path guard (3 dạng input), Unicode, create/duplicate/open project, settings default/roundtrip/corrupt.

## B2 — Build Windows

```powershell
cd CreatorFlow.UI/vite-project; npm run build; cd ../../..
dotnet build CreatorFlow.App/CreatorFlow.App.csproj -f net10.0-windows10.0.19041.0
```

- **Expected**: 0 error/0 warning.

## B3 — Chạy app & evidence

```powershell
dotnet run --project CreatorFlow.App/CreatorFlow.App.csproj -f net10.0-windows10.0.19041.0
```

1. Vào `/workspace` → tạo project `demo` → thư mục `data/workspaces/demo` tồn tại.
2. Trong project: tạo file `note.txt` nội dung `hello` → thấy trong cây → mở xem đúng `hello`.
3. Tạo lại project `demo` → báo trùng.
4. Đóng app → mở lại → chọn `demo` → thấy `note.txt` cũ.
5. Đổi tên file, xóa file (có confirm).

**Evidence**: screenshot các bước → `specs/002-personal-workspace/evidence/`.

## B4 — Regression

- Trang `/` (demo PlatformInfo) vẫn hiển thị đúng như trước.
- Test suite cũ pass (đã gộp B1).
