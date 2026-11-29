# Research: Linux Desktop Target

**Feature**: 001-linux-gtk4-target | **Date**: 2026-11-29
**Input**: Technical Context từ [plan.md](./plan.md) — mọi NEEDS CLARIFICATION đã resolve.

## R1 — Backend platform cho Linux

- **Decision**: Dùng `Microsoft.Maui.Platforms.Linux.Gtk4` (+ `.BlazorWebView`) `0.1.0-preview.16.26575.3` — prefix Microsoft (NuGet ID reserved), phát từ repo `dotnet/maui-labs` (`platforms/Linux.Gtk4/`), có docs Microsoft chính thức (cập nhật 13/10/2026).
- **Rationale**: Đúng yêu cầu "MAUI GTK4 host + BlazorWebView (WebKitGTK6)"; render control MAUI ra widget GTK4 thật qua GirCore; Blazor Hybrid đi qua WebKitGTK 6.x; giữ nguyên kiến trúc multi-host + MAUI controls cho tính năng native tương lai.
- **Alternatives considered**:
  - `Platform.Maui.Linux.Gtk4*` (community, bản 0.6.0) — **bị superseded**, docs nói "no longer recommended, don't mix".
  - Photino.Blazor / InfiniFrame — ổn định hơn nhưng không phải MAUI, mất MAUI controls → giữ làm fallback với ngưỡng chặt (R9).
  - Avalonia + WebView — kiến trúc khác hoàn toàn, không phải yêu cầu.
- **Verified** (builder check, 2026-11-29): package có thật trên nuget.org, có group `net10.0`, floor `Microsoft.Maui.Controls 10.0.41` thật; template `maui-linux-gtk4` có symbol `blazor`.

## R2 — Cấu trúc project: head riêng vs multi-TFM

- **Decision**: Head project riêng `CreatorFlow.App.Linux` (net10.0 thuần, `Sdk=Razor`) cạnh `CreatorFlow.App`.
- **Rationale**: Docs Microsoft khẳng định "không có TFM `-linux` chính thức → dùng Linux head project pattern"; `UseMaui=true` + workload MAUI không hỗ trợ trên TFM portable ("the maui workload is not supported on Linux"); head không cần workload; entry point `Main()` của GTK xung đột với Appxaml/WinUI.
- **Alternatives**: Multi-TFM nhồi `net10.0` vào `CreatorFlow.App` (loại — đấu tooling mọi nơi, docs khuyên chống); tách solution ngay từ đầu (chưa cần — xem exit policy plan.md).

## R3 — Tham chiếu project của head

- **Decision**: Head ref trực tiếp `CreatorFlow.UI` + `CreatorFlow.Core`.
- **Rationale**: `net10.0` không consume được project target `net10.0-windows10.0.19041.0` (NU1201) → không thể ref `CreatorFlow.App`. UI đã target `net10.0` thuần và ref Core → chuỗi `App.Linux → UI → Core` đúng one-way rule. Ref thẳng Core (mặc dù transitive chạy) để tự-document hóa ràng buộc.
- **Alternatives**: Ref qua App (không tương thích TFM); chuyển App sang multi-TFM có cả `net10.0` (đấu `UseMaui`, ngoài scope, đụng App đóng băng).

## R4 — Đăng ký platform của head

- **Decision**: Head gọi `PlatformInfo.SetPlatform(HostPlatform.Linux)` trực tiếp trong `MauiProgram` của nó.
- **Rationale**: Tất định, không phụ thuộc package phụ. Backend báo `DeviceInfo.Platform = DevicePlatform.Create("GTK")` — chỉ có khi bật `.Essentials` (mình không bật). `HostPlatform.Linux` đã có trong enum; `IsMaui(Linux)=true` đã đúng; `ResolveRenderMode→null` đã đúng → **Core production code không đổi**.
- **Alternatives**: Bật `.Essentials` + map `DevicePlatform.Create("GTK")` (thêm dependency + C# mapping thừa cho v1); sửa `MapToCorePlatform` trong App (App đóng băng, và App không chạy trên GTK).

## R5 — Host page (`wwwroot/index.html`)

- **Decision**: Link một nguồn vào head: `<Content Include="..\CreatorFlow.App\wwwroot\index.html" Link="wwwroot\index.html" />`. Fallback 1: copy vào head nếu static web asset manifest không gom file link; Fallback 2: `CopyToOutputDirectory` nếu GTK BlazorWebView đọc từ filesystem.
- **Rationale**: App đóng băng (không sửa file App); không drift giữa các host. Static assets `_content/CreatorFlow.UI/...` đến qua ProjectReference giống cả hai host.
- **Alternatives**: Dời `index.html` vào `CreatorFlow.UI` (sạch hơn nhưng đụng `MainPage.xaml` App + Windows regression) → **refactor tương lai riêng**, không v1; copy ngay (drift).

## R6 — XAML trong head

- **Decision**: Mirror `App.xaml` + `MainPage.xaml` bằng XAML (docs: `*.xaml` vẫn được compile bởi pipeline MAUI XAML trong head). Fallback: build page bằng C# (`new BlazorWebView { … }`) nếu pipeline không chạy.
- **Rationale**: Docs khẳng định XAML hoạt động; mirror giữ hành vi giống hệt App; shell ~10-15 dòng/host, chấp nhận trùng lặp có chủ đích (mỗi host sở hữu shell của mình).
- **Alternatives**: Code-built page (ít rủi ro hơn nhưng lệch format với App — để làm fallback); linked XAML chéo assembly (x:Class không match assembly → không chạy).

## R7 — Môi trường build & verify

- **Decision**:
  - **Build compile check (Windows)**: `dotnet build CreatorFlow.App.Linux/CreatorFlow.App.Linux.csproj` — spike **đầu tiên** sau scaffold.
  - **Runtime (chính)**: WSL2 Kali + WSLg — cài `libgtk-4-dev libwebkitgtk-6.0-dev gobject-introspection libgirepository1.0-dev gir1.2-gtk-4.0 gir1.2-webkit-6.0 pkg-config`; .NET SDK 10 qua `dotnet-install.sh` (Kali không có apt feed MS chính thức); `dotnet run --project CreatorFlow.App.Linux`.
  - **Env fallback**: `GDK_BACKEND=x11 GSK_RENDERER=cairo` nếu WSLg thiếu GL (maui-labs CI cũng chạy cairo).
  - **Dự phòng**: Ubuntu máy thật qua XPipe/SSH (đã setup IP + key) nếu WSL không dùng được từ session agent (builder check từng thấy `wsl -l -v` treo >120s → **Bước 0: xác nhận WSL sống trước mọi việc**).
- **Rationale**: GTK4/WebKitGTK là system lib Linux — không run trên Windows. Kali = WSL distro sẵn có trên máy. WSLg cho GUI local không cần SSH.
- **Alternatives**: Chạy tay bởi user (đã chốt: agent tự chạy, user review evidence); xvfb headless (không đáp ứng AC "cửa sổ thật" + screenshot bắt buộc).

## R8 — Rào cản buildTransitive của package GTK

- **Decision**: Spike AC1 (build Windows) ngay sau scaffold; giữ project trong `CreatorFlow.slnx`; **exit policy**: nếu build solution Windows bị phá và không fix được trong effort hợp lý → chuyển `CreatorFlow.App.Linux` ra solution riêng (`CreatorFlow.Linux.slnx`) hoặc loại khỏi build mặc định + ghi AGENTS.md, AC1 redefine = "build standalone trên Windows".
- **Rationale**: Package GTK ship `buildTransitive/*.targets` (AppImage/Deb/Flatpak) chạy mỗi lần build project đó + kéo `Maui.Controls 10.0.41` lệch `$(MauiVersion)` của App → có thể phá workflow Windows hằng ngày.
- **Alternatives**: Tách solution ngay (mất "target first-class", chưa có bằng chứng cần); chấp nhận AC1 fail (vi phạm gate).

## R9 — Ngưỡng fallback Photino (Rủi ro backend experimental)

- **Decision**: Chỉ coi Hướng A "vỡ" khi (1) template official `maui-linux-gtk4 --blazor true` render được BlazorWebView trên đúng môi trường đó (làm chuẩn — tách lỗi môi trường) **VÀ** (2) app mình không render được sau tối đa **2 iteration fix** (mỗi iteration: check issue tracker `dotnet/maui-labs` + thử preview mới nhất + sửa theo bằng chứng), và blocker nằm phía backend. Khi đó: **dừng, mang quyết định chuyển C cho user** — không tự ý switch.
- **Rationale**: Backend experimental ("sẽ đổi giữa các release, không hỗ trợ chính thức") — cần ngưỡng khách quan tránh mài vô hạn hoặc bỏ sớm. Template làm chuẩn tách "môi trường xấu" khỏi "tích hợp sai".
- **Alternatives**: Không fallback (mài tới cùng — bung plan); ngưỡng theo thời gian (mơ hồ, không khách quan).

## R10 — Lock version & upgrade policy

- **Decision**: Pin cả hai package `0.1.0-preview.16.26575.3` (phát hành 26/11/2026 — mới nhất tại thời điểm research). Upgrade = hành vi riêng, re-verify toàn bộ AC.
- **Rationale**: Preview đổi giữa các bản; version cụ thể trong csproj để build tái lập.
- **Alternatives**: Version floating (`*`/range) — build không tái lập, chấp nhận break bất ngờ.

## Unknowns còn lại (không chặn plan — xử lý lúc implement)

| Unknown | Cách xử lý lúc implement |
|---|---|
| Namespace/exact API `UseMauiAppLinuxGtk4`, `GtkMauiApplication`, `AddMauiBlazorWebView().UsePlatformHandler<BlazorWebViewHandler>()` | Docs cho mẫu; verify trên package thật (IntelliSense/assembly) |
| Static web asset manifest có gom file wwwroot link từ ngoài project không | Build + chạy thật → chọn link/copy theo bằng chứng |
| Package name GTK/WebKit trên Kali có khớp Ubuntu không | `apt-cache search` khi setup; lệch → Ubuntu XPipe |
| WSL khởi động ổn định từ session agent | **Bước 0** của quickstart: `wsl -l -v` + test app mẫu |
| XAML pipeline có chạy trong head không | Build thử; fail → fallback C# page (R6) |
