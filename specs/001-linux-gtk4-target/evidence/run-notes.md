# Run Notes — Linux verification (AC3)

**Ngày:** 2026-11-30 | **Người thực hiện:** agent (OpenCode) + user xác nhận CSS/navigation

## Môi trường

| Thành phần | Giá trị |
|---|---|
| Distro | Kali GNU/Linux Rolling trên **WSL2** (`kali-linux`) |
| WSL | 3.0.5.0 — kernel 6.18.58.1-1, **WSLg 1.0.79** |
| .NET SDK | **10.0.404** (cài bằng `dotnet-install.sh` vào `~/.dotnet` — Kali không có apt feed MS) |
| GTK | **4.22.4** (`pkg-config --modversion gtk4`) |
| WebKitGTK | **6.0 — 2.52.6** (`pkg-config --modversion webkitgtk-6.0`) |
| Packages cài thêm | `libgtk-4-dev libwebkitgtk-6.0-dev gobject-introspection libgirepository1.0-dev gir1.2-gtk-4.0 gir1.2-webkit-6.0 pkg-config libicu-dev` |

## Công thức chạy ĐÚNG (đã kiểm chứng)

Repo có sẵn script: `CreatorFlow.App.Linux/run-wslg.sh` (LF endings, chạy bằng `bash`).

```bash
export DISPLAY=:0 WAYLAND_DISPLAY=wayland-0
export XDG_RUNTIME_DIR=/mnt/wslg/runtime-dir PULSE_SERVER=/mnt/wslg/PulseServer
export GDK_BACKEND=wayland GSK_RENDERER=cairo
cd /mnt/d/Code/CreatorFlow
dbus-run-session -- dotnet run --project CreatorFlow.App.Linux/CreatorFlow.App.Linux.csproj
```

→ Cửa sổ **`CreatorFlow (kali-linux)`** hiện trên desktop Windows, kích thước thật **1308×829** (Window.Width/Height = 1280×800 + chrome).

## Bằng chứng

| File | Nội dung |
|---|---|
| `linux-home.png` | Cửa sổ GTK thật, Home page: **`Group: Maui` · `Platform: Linux` · `PlatformRenderModes.Auto: null (MAUI)`** |
| `windows-home.png` | App Windows (đối chứng): Counter page, nút "Click me" styled (Tailwind) |
| `build-windows.log` | `dotnet build CreatorFlow.App.Linux` trên Windows — 0 errors / 0 warnings |
| `test-results.txt` | `dotnet test --project CreatorFlow.Test` — **7/7 pass** |
| CSS + navigation | **User tự kiểm chứng** trên cửa sổ Linux (2026-11-30) |

## Vấn đề gặp & cách giải (quan trọng — đã đưa vào AGENTS.md)

1. **`wwwroot` link ảo → crash.** Debug static-web-assets loader của WebKitGTK dùng `PhysicalFileProvider` trên thư mục wwwroot thật của project → file `Content Link` không tồn tại vật lý gây `DirectoryNotFoundException`. **Fix:** target `SyncHostPage` auto-copy `index.html` từ `CreatorFlow.App` lúc build (single source, không drift).
2. **Host page phải ở root.** Razor SDK mặc định đẩy wwwroot của head vào `_content/CreatorFlow.App.Linux/` → `HostPage=wwwroot/index.html` 404. **Fix:** `StaticWebAssetBasePath=/` trong csproj (giống App MAUI).
3. **WSLg + X11 → cửa sổ 1×1 px.** Tái hiện trên **cả app lẫn template official** `maui-linux-gtk4 --blazor true` → **vấn đề môi trường, không phải lỗi tích hợp** (không kích hoạt ngưỡng fallback Photino). **Fix:** `GDK_BACKEND=wayland` + đủ env WSLg.
4. **`/dev/dri` permission denied → không có GPU** (EGL/Vulkan warnings). **Fix:** `GSK_RENDERER=cairo` (software rendering — đúng cách maui-labs CI chạy). Warnings vẫn in ra nhưng vô hại.
5. **Không có D-Bus session** trên WSL mặc định → GTK app không activate đúng. **Fix:** `dbus-run-session -- dotnet run …`.
6. **Screenshot:** X11 `XGetImage` root/window đều `BadMatch` trên WSLg (kể cả XComposite). Chụp từ **phía Windows** bằng `CopyFromScreen` theo rect của cửa sổ WSLg (title `CreatorFlow (kali-linux)`).

## Ngoài phạm vi / biết trước

- WSL từng hỏng (wsl.exe treo hàng loạt, `wsl --shutdown` crash) — user repair bằng `wsl --update`; sau đó WSL hoạt động bình thường.
- EGL/Vulkan warnings là **môi trường WSLg** (không phải lỗi app) — không ảnh hưởng render (cairo).
- `CreatorFlow.UI.styles.css` (scoped bundle) không nằm ở root trên **cả hai** host — hành vi giống nhau Windows/Linux (parity), style thật đến từ `_content/CreatorFlow.UI/build/assets/styles.css`.
