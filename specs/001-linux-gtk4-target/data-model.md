# Data Model: Linux Desktop Target

**Feature**: 001-linux-gtk4-target | **Date**: 2026-11-29

Không có dữ liệu persist mới (Storage: N/A). Model dưới đây mô tả **trạng thái nền tảng** và **cấu hình build** — hai "entity" duy nhất feature này đụng tới.

## Entities

### 1. `HostPlatform` (enum — `CreatorFlow.Core/Platform/HostPlatform.cs`)

Đại diện host/process đang chạy. Giá trị:

| Giá trị | Nhóm | Ý nghĩa |
|---|---|---|
| `Android`, `Ios`, `MacCatalyst`, `Windows`, **`Linux`** | Maui (desktop/mobile host) | App chạy native, Blazor render trong WebView của app |
| `Server`, `WebAssembly` | Blazor (web host) | Web app (tương lai — chưa đăng ký trong v1) |

- **Validation**: giá trị phải thuộc enum; host mới gọi `SetPlatform` với đúng giá trị của mình.
- **Linux** đã tồn tại từ feature PlatformInfo — feature này **không thêm giá trị mới**, chỉ là host đầu tiên thực sự dùng nó.

### 2. `PlatformInfo` (static state — `CreatorFlow.Core/Platform/PlatformInfo.cs`)

| Field | Kiểu | Quy tắc |
|---|---|---|
| `Group` | `PlatformGroup` (`Maui` \| `Blazor`) | Derived: Android…Linux → `Maui`; Server/WebAssembly → `Blazor` |
| `Platform` | `HostPlatform?` | `null` trước khi host gọi `SetPlatform` |
| `RenderMode` (derived) | `RenderMode?` | **Không lưu** — tính qua `ResolveRenderMode(intent)` |

**State transition**:

```
[Unset]  --SetPlatform(p)-->  [Set: Group=IsMaui(p), Platform=p]
[Set]    --SetPlatform(p')--> [Set: ghi đè (latest call wins)]
```

**Truth table `ResolveRenderMode(intent)`** (hành vi spec FR-003):

| Group | intent = Server | intent = WebAssembly | intent = Auto |
|---|---|---|---|
| `Maui` (kể cả Linux) | `null` | `null` | `null` |
| `Blazor` | `Server` | `WebAssembly` | `Auto` |

- **Validation (test)**: `SetPlatform(HostPlatform.Linux)` → `Group=Maui`, `Platform=Linux`, mọi intent → `null`.
- **Invariant**: mỗi process có đúng một host → `SetPlatform` gọi một lần lúc startup (không có multi-tenant state).

### 3. Host registration map (ai set gì)

| Host | Project | Nguồn giá trị | Ghi chú |
|---|---|---|---|
| Windows/Android/iOS/Mac | `CreatorFlow.App` | `DeviceInfo.Platform` → `MapToCorePlatform` (WinUI→Windows, …) | **Không đổi** — App đóng băng |
| **Linux (mới)** | `CreatorFlow.App.Linux` | **Trực tiếp `HostPlatform.Linux`** | Không bật Essentials/DeviceInfo (research R4) |

### 4. Build configuration

| Hạng giá trị | Vị trí | Quy tắc |
|---|---|---|
| Package pin `0.1.0-preview.16.26575.3` (Gtk4 + Gtk4.BlazorWebView) | `CreatorFlow.App.Linux.csproj` | Cùng version cho cả hai; upgrade = re-verify AC |
| TFM | `CreatorFlow.App.Linux = net10.0`; App giữ nguyên | Không thêm TFM linux (không tồn tại) |
| Reference graph | `App.Linux → UI → Core`; `App → UI → Core` | Một chiều, không đảo (G1) |
| Host page | `wwwroot/index.html` link từ App vào head | Một nguồn; fallback copy (research R5) |

## Relationships (tóm tắt)

```
CreatorFlow.App.Linux ──ref──► CreatorFlow.UI ──ref──► CreatorFlow.Core
        │                                                   ▲
        │ set PlatformInfo.SetPlatform(Linux) ───────────────┘ (state, not ref)
        └── mirror shell (App/MainPage XAML) từ CreatorFlow.App (copy/link, không ref)
```
