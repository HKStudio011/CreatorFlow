# Quickstart — Validate Linux Desktop Target

**Feature**: 001-linux-gtk4-target | **Date**: 2026-11-29
**Mục đích**: script kiểm chứng end-to-end cho spec AC — đây là **run/validation guide**, không phải hướng dẫn implement (chi tiết code nằm ở [plan.md](./plan.md) + [tasks.md](./tasks.md)).

## Prerequisites

| Thành phần | Cho bước | Ghi chú |
|---|---|---|
| Windows + .NET SDK 10 + MAUI workload | B1, B2, B7 | Đã có (dev machine hiện tại) |
| `CreatorFlow.UI` đã build (vite) | B1, B7 | `npm run build` trước mọi `dotnet build` (AGENTS.md) |
| WSL2 distro **Kali** + **WSLg** | B0, B3–B6 | Dự phòng: Ubuntu thật qua XPipe/SSH |
| **Node.js/npm** (build frontend — bắt buộc, assets bị gitignore) | B3.5 | Chạy trên Windows host cũng được khi repo qua `/mnt/<drive>/...` |
| Trong WSL: GTK4 + WebKitGTK6 dev packages | B3 | `apt` list ở B3 |
| Trong WSL: .NET SDK 10 | B3 | qua `dotnet-install.sh` (Kali không có feed MS) |

## Bước thực hiện

### B0 — Kiểm WSL sống (blocker check)

```powershell
wsl -l -v          # phải ra bảng distro trong <30s; treo >120s = WSL không ổn định
wsl -d kali-linux -- echo OK
```

- **Expected**: `OK`. Nếu fail → dừng, chuyển dự phòng Ubuntu XPipe/SSH (báo user).
- *Lý do có bước này*: builder check từng thấy `wsl -l -v` treo >120s từ session agent.

### B1 — Spike: build compile trên Windows (AC1)

```powershell
dotnet build CreatorFlow.App.Linux/CreatorFlow.App.Linux.csproj
```

- **Expected**: `0 Error(s)`.
- Fail → xem exit policy [plan.md](./plan.md) (R8): fix sớm → giữ trong slnx; không fix được → tách solution riêng + ghi AGENTS.md.
- Đây là bước **đầu tiên** sau scaffold — purpose: lộ vấn đề `buildTransitive` targets của package GTK sớm.

### B2 — Test suite (AC2)

```powershell
dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj
```

- **Expected**: `Passed!` toàn bộ, gồm test mới `SetPlatform(HostPlatform.Linux)` (Maui group + ResolveRenderMode null).

### B3 — Setup môi trường WSL (lần đầu)

```bash
wsl -d kali-linux
sudo apt install libgtk-4-dev libwebkitgtk-6.0-dev gobject-introspection \
  libgirepository1.0-dev gir1.2-gtk-4.0 gir1.2-webkit-6.0 pkg-config libicu-dev
# .NET SDK 10 (Kali không có apt feed MS):
curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0
export DOTNET_ROOT=$HOME/.dotnet && export PATH=$PATH:$DOTNET_ROOT
dotnet --version   # Expected: 10.x (đã kiểm chứng: 10.0.404)
```

- Package name lệch trên Kali → `apt-cache search webkitgtk` tìm tên đúng; vẫn không có → dự phòng Ubuntu.

### B3.5 — Build frontend (bắt buộc — assets bị gitignore)

```bash
cd CreatorFlow.UI/vite-project && npm ci && npm run build
```

- `CreatorFlow.UI/wwwroot/build/` không có trong git → thiếu bước này app mở nhưng **trần style** (không đạt FR-002).
- Chạy trên Windows host cũng được (repo dùng chung qua `/mnt/<drive>/...`). `run-wslg.sh` fail-fast nếu thiếu asset.

### B4 — Chạy app trên Linux (AC3 — core)

```bash
cd /mnt/d/Code/CreatorFlow     # (hoặc clone repo vào WSL filesystem — nhanh hơn mounts)
bash CreatorFlow.App.Linux/run-wslg.sh
```

- **Expected**: cửa sổ GTK `CreatorFlow (kali-linux)` mở trên desktop Windows → Home page render: `Group: Maui` · `Platform: Linux` · `PlatformRenderModes.Auto: null (MAUI)`, styling Tailwind áp dụng.
- Script đã gói sẵn env bắt buộc (wayland + cairo + dbus + WSLg runtime dir) — **đã kiểm chứng 2026-11-30** (xem `evidence/run-notes.md`).
- Crash/blank → **B5** trước, **B6** nếu nghi backend.

### B5 — Gotchas môi trường WSLg (đã kiểm chứng)

- **X11 (`GDK_BACKEND=x11`) → cửa sổ 1×1 px** trên WSLg (tái hiện cả trên template official) → **bắt buộc `GDK_BACKEND=wayland`** + đủ env WSLg (`DISPLAY`, `WAYLAND_DISPLAY`, `XDG_RUNTIME_DIR=/mnt/wslg/runtime-dir`, `PULSE_SERVER`).
- **GPU không khả dụng** (`/dev/dri` permission denied) → `GSK_RENDERER=cairo`; EGL/Vulkan warnings là bình thường, bỏ qua (FR-006 software rendering đạt).
- **Thiếu D-Bus session** → chạy qua `dbus-run-session -- dotnet run …`.
- **Chụp screenshot:** X11 `XGetImage` trên WSLg luôn `BadMatch` → chụp từ phía Windows (`CopyFromScreen` theo window rect, title `CreatorFlow (kali-linux)`).

### B6 — Template baseline (chỉ khi app mình không render — ngưỡng R9)

```bash
dotnet new install Microsoft.Maui.Platforms.Linux.Gtk4.Templates --prerelease
dotnet new maui-linux-gtk4-app -n Baseline.Blazor --blazor true
cd Baseline.Blazor && dotnet run
```

- **Expected**: template render được → môi trường OK, lỗi ở tích hợp của mình → fix (tối đa **2 iteration**: check issue tracker `dotnet/maui-labs` + preview mới nhất + sửa theo bằng chứng).
- Template **cũng không render** → môi trường xấu (không phải app) → xử lý môi trường, không tính iteration.
- Đạt ngưỡng 2 iteration mà vẫn fail do backend → **dừng, hỏi user** trước khi đổi hướng (Photino).

### B7 — Regression Windows (AC4)

```powershell
# trên Windows
dotnet build CreatorFlow.App/CreatorFlow.App.csproj -f net10.0-windows10.0.19041.0
# rồi F5 trong IDE — app chạy, Home page như trước
```

- **Expected**: build 0 error; app Windows chạy không đổi.

## Evidence package (AC3 — bắt buộc)

Lưu vào `specs/001-linux-gtk4-target/evidence/`:

| File | Nội dung |
|---|---|
| `linux-home.png` | Screenshot cửa sổ app thật — Home page render đúng (đủ3 dòng Group/Platform/RenderMode) |
| `build-windows.log` | Output B1 (0 errors) |
| `test-results.txt` | Output B2 (tất cả pass) |
| `run-notes.md` | Phiên bản môi trường (Kali/Ubuntu, GTK/WebKit versions), env vars đã dùng, các bước đã làm khác hướng dẫn |

**Log KHÔNG thay thế được screenshot** (FR-007).

## AC mapping

| AC | Bước |
|---|---|
| FR-001/002/003, US1 scenarios 1–4, SC-001, SC-004 | B0→B4 (+B5/B6 nếu cần) + evidence |
| FR-004, US2, SC-002, SC-003 | B1 + B2 + B7 |
| FR-005, US3, SC-005 | AGENTS.md viết theo B1–B7, review lại bằng fresh run |
| FR-006 | B5 chứng minh software rendering path |
| FR-007 | evidence package trên |
