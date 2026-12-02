# Implementation Plan: M1 — Infinite Canvas cơ bản

**Branch**: `004-m1-infinite-canvas` | **Date**: 2026-12-02 | **Spec**: [spec.md](./spec.md)

## Summary

Thêm **infinite canvas** cho CreatorFlow Personal: model `CanvasDocument` (nodes/edges) trong Core lưu vào `canvas.json` của project (M0), node editor bằng **Z.Blazor.Diagrams 3.0.5** (net10.0, thuần Blazor), 4 loại node `text`/`image`/`video`/`audio` với preview asset từ `assets/`, tạo/xóa edge, kéo vị trí, zoom/pan, lưu/mở nguyên trạng. Evidence theo rule: **không screenshot** — test Core + build + artifact + user xác nhận.

## Technical Context

**Language/Version**: C# / .NET 10 — Core net10.0 thuần, UI Razor, App MAUI WinUI.
**Primary Dependencies**: **`Z.Blazor.Diagrams` 3.0.5** (node editor thuần Blazor: nodes/ports/links, pan/zoom, groups, custom node component, selection, navigator); `System.Text.Json` cho persistence; BCL cho asset IO qua `IWorkspaceFiles`.
**Storage**: `canvas.json` trong project (M0); asset file trong `<project>/assets/`.
**Testing**: xunit v3 — Core model + persistence + xóa node kèm edge + asset copy exclusive.
**Target Platform**: Windows (chặn release); Linux best-effort.
**Project Type**: desktop-app (MAUI Blazor Hybrid).
**Performance Goals**: canvas mượt với ~50 node (spike hiệu năng Z.Blazor.Diagrams trong WebView2; nếu lag → giảm scope hoặc đổi lib).
**Constraints**: (1) **không screenshot** cho evidence; (2) không kéo framework JS lớn (React/Vue) — Z.Blazor.Diagrams thuần Blazor; (3) giữ one-way App → UI → Core; (4) docs Việt, code Anh + XML doc.
**Scale/Scope**: ~4 file Core + 1 trang canvas + vài node components + tests. Không agent/generation/timeline.

## Constitution Check

| Gate | Đánh giá |
|---|---|
| G1 — One-way ref | ✅ Core model thuần; UI dùng Z.Blazor.Diagrams (RCL) |
| G2 — Core sạch, test được | ✅ model + persistence thuần BCL |
| G3 — Ngôn ngữ | ✅ docs Việt, code Anh + XML doc |
| G4 — Test gate | ✅ unit test model/persistence + build + user xác nhận UI |
| G5 — Một nguồn plan | ✅ plan này (Spec Kit) |
| G6 — Thứ tự build | ✅ npm run build trước dotnet build khi đụng frontend |

**Kết quả**: PASS.

## Project Structure

### Source Code

```text
CreatorFlow.Core/
└── Canvas/
    ├── CanvasDocument.cs      # { nodes[], edges[] }
    ├── CanvasNode.cs          # { id, type, x, y, data }
    ├── CanvasEdge.cs          # { id, source, target }
    ├── CanvasNodeType.cs      # enum: text|image|video|audio (M1)
    ├── CanvasNodeData.cs      # { textContent?, assetPath? }
    └── CanvasStore.cs         # load/save canvas.json qua IWorkspaceFiles + xóa node kèm edge + thêm asset

CreatorFlow.Test/
└── CanvasStoreTests.cs        # roundtrip, xóa node kèm edge, asset exclusive, file hỏng

CreatorFlow.UI/Components/
├── Pages/
│   └── Canvas.razor           # route /canvas/{projectName}: node editor + toolbar lưu
└── Canvas/
    ├── TextNodeWidget.razor   # node text (edit nội dung)
    └── AssetNodeWidget.razor  # node image/video/audio (preview)
```

**Structure Decision**: model/persistence trong Core (test được độc lập); Z.Blazor.Diagrams chỉ ở UI (RCL) — đúng one-way.

## Complexity Tracking

> Không có violation.
