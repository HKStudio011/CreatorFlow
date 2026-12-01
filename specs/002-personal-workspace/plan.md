# Implementation Plan: Personal Workspace (M0)

**Branch**: `002-personal-workspace` | **Date**: 2026-12-01 | **Spec**: [spec.md](./spec.md)

**Input**: Feature specification from `/specs/002-personal-workspace/spec.md` + umbrella design `docs/superpowers/specs/2026-12-01-creatorflow-personal-design.md`

## Summary

Nền workspace dạng file cho CreatorFlow Personal: `IWorkspaceFiles` (atomic write, exclusive create, path guard), `WorkspaceService` (tạo/mở/list project dạng thư mục), `SettingsService` (settings.json full-overwrite, safe read), và UI tối thiểu (chọn/tạo project + file tree). Tất cả trong `CreatorFlow.Core/Workspace/` (không ref MAUI/ASP.NET), UI trong `CreatorFlow.UI`, đăng ký DI ở cả 2 host. Đây là nền cho mọi phase sau (canvas/agent/media/timeline).

## Technical Context

**Language/Version**: C# / .NET 10 — Core net10.0 thuần.
**Primary Dependencies**: chỉ BCL (`System.IO`, `System.Text.Json`) — không thêm package cho M0. UI: Razor + Tailwind (đã có).
**Storage**: file system — `data/workspaces/` (dev), `%AppData%/CreatorFlow/workspaces/` (packaged); `settings.json` app-level.
**Testing**: xunit v3 MTP — `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj`.
**Target Platform**: Windows (chặn release), App.Linux best-effort.
**Constraints**: Core không ref MAUI/ASP.NET; mọi file IO của các phase sau phải qua `IWorkspaceFiles`; atomic + path guard bắt buộc.

## Constitution Check

| Gate | Đánh giá |
|---|---|
| G1 one-way ref | ✅ Core module mới không ref MAUI; UI dùng Core qua DI |
| G2 Core sạch/test được | ✅ File service + settings test bằng temp dir |
| G3 ngôn ngữ | ✅ Docs tiếng Việt, code tiếng Anh + XML doc |
| G4 test gate | ✅ Test mới cho mọi behavior + evidence app thật |
| G5 một nguồn plan | ✅ Chỉ Spec Kit, design doc umbrella đã gộp |
| G6 thứ tự build | ✅ npm build trước dotnet build khi đụng frontend |

**Kết quả**: PASS.

## Project Structure

### Documentation (this feature)

```text
specs/002-personal-workspace/
├── spec.md plan.md research.md data-model.md quickstart.md tasks.md
├── contracts/workspace-files-contract.md
└── evidence/ (cuối feature)
```

### Source Code (repository root)

```text
CreatorFlow.Core/Workspace/
├── IWorkspaceFiles.cs          # contract file service (per-project root)
├── WorkspaceFiles.cs           # implementation: atomic, exclusive, guard
├── WorkspaceService.cs         # list/create/open project, validate tên
├── WorkspacePaths.cs           # resolve root (dev vs packaged)
├── AppSettings.cs              # model cài đặt (providers để trống cho phase sau)
└── SettingsService.cs          # settings.json full-overwrite, safe read

CreatorFlow.UI/Components/
├── WorkspaceHome.razor         # list + tạo project
└── ProjectFiles.razor          # file tree + xem text + tạo/đổi tên/xóa

CreatorFlow.App/MauiProgram.cs  # + DI WorkspaceService/SettingsService
CreatorFlow.App.Linux/MauiProgram.cs # + DI giống App

CreatorFlow.Test/
├── WorkspaceFilesTests.cs      # atomic/exclusive/guard/unicode/CRUD
├── WorkspaceServiceTests.cs    # create/validate/duplicate/list/open
└── SettingsServiceTests.cs     # default/roundtrip/corrupt fallback
```

## Complexity Tracking

Không có violation — theo đúng các gate.
