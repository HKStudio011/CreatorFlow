# Implementation Plan: M0 — Workspace

**Branch**: `003-m0-workspace-project` | **Date**: 2026-12-01 | **Spec**: [spec.md](./spec.md)

**Input**: Feature specification from `/specs/003-m0-workspace-project/spec.md`

## Summary

Xây nền **workspace dạng file** cho CreatorFlow Personal: `IWorkspaceFiles` (Core) với atomic write + exclusive create + path guard, quản lý project (tạo/liệt kê/mở), `AppSettings` (settings.json singleton), và UI tối thiểu để tạo/mở project + xem file tree. Đây là nền cho toàn bộ lộ trình M1–M7 (canvas/agent/media/timeline đều đọc-ghi vào project).

## Technical Context

**Language/Version**: C# / .NET 10 — Core net10.0 thuần (không reference MAUI/ASP.NET), UI Razor class library, App MAUI WinUI.
**Primary Dependencies**: chỉ BCL (`System.IO`, `System.Text.Json`) — không thêm package cho file service; UI dùng Razor + Tailwind sẵn có.
**Storage**: **File-based** — `data/workspaces/` (dev), `%AppData%/CreatorFlow/workspaces/` (đóng gói); `settings.json` app-level; `canvas.json` rỗng khi tạo project.
**Testing**: xunit v3 trên MTP — `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj`.
**Target Platform**: Windows (chặn release); Core đa nền (Linux best-effort).
**Project Type**: desktop-app (MAUI Blazor Hybrid).
**Performance Goals**: thao tác file project nhỏ — không yêu cầu benchmark; tạo project < 1s.
**Constraints**: (1) **không screenshot** cho evidence (user chốt 2026-12-01) — dùng test + artifact + user xác nhận; (2) giữ one-way reference App → UI → Core; (3) atomic write + path guard bắt buộc; (4) docs tiếng Việt, identifier tiếng Anh + XML doc.
**Scale/Scope**: ~5 file Core mới + 1–2 trang Razor + test mới. Không đụng canvas/agent/media.

## Constitution Check

*GATE: áp dụng nguyên tắc thực hành từ AGENTS.md (de-facto constitution; `.specify/memory/constitution.md` vẫn placeholder).*

| Gate | Yêu cầu | Đánh giá |
|---|---|---|
| G1 — Tham chiếu một chiều | App → UI → Core, không đảo | ✅ Core mới không ref MAUI/ASP.NET |
| G2 — Core sạch, test được | Logic thuần net10 | ✅ File service + settings thuần BCL |
| G3 — Ngôn ngữ | Docs Việt, code Anh + XML doc | ✅ |
| G4 — Test gate | Xong khi test pass + kiểm chứng | ✅ Unit test cho mọi acceptance US2/US3 |
| G5 — Một nguồn plan | Spec Kit duy nhất | ✅ Design doc đã approve; plan này gộp từ nó |
| G6 — Thứ tự build | `npm run build` trước `dotnet build` khi đụng frontend | ✅ Có trang Razor mới → chạy npm build trước |

**Kết quả**: PASS (0 violations).

## Project Structure

### Documentation (this feature)

```text
specs/003-m0-workspace-project/
├── spec.md / plan.md / tasks.md
├── checklists/requirements.md
└── (evidence: test-results.txt + run-notes.md — KHÔNG screenshot)
```

### Source Code

```text
CreatorFlow.Core/
└── Workspace/
    ├── IWorkspaceFiles.cs       # contract: list/read/write/rename/remove/mkdir
    ├── WorkspaceFiles.cs        # implementation: atomic write, exclusive, path guard
    ├── WorkspaceEntry.cs        # { name, path, type(file|directory) }
    ├── ProjectInfo.cs           # { name, directory }
    ├── ProjectStore.cs          # tạo/liệt kê/mở project + init canvas.json
    ├── AppSettings.cs           # settings.json model + load/save (singleton service)
    └── WorkspacePaths.cs        # root workspace (dev vs AppData) + resolve/guard

CreatorFlow.Test/
└── WorkspaceTests.cs            # US2/US3 acceptance: atomic/exclusive/guard/rename/settings/project

CreatorFlow.UI/Components/
└── Projects.razor               # tạo project, danh sách, file tree (route /projects)
```

**Structure Decision**: Core chia theo feature folder `Workspace/` (đúng design §5.1). UI chỉ 1 trang mới để chứng minh workflow, không làm canvas ở phase này.

## Complexity Tracking

> Không có violation — Constitution Check PASS.
