# Implementation Plan: M3 — ComfyUI Media Generation

**Branch**: `006-m3-comfyui-media` | **Date**: 2026-12-04 | **Spec**: [spec.md](./spec.md)

## Summary

Sinh ảnh/video bằng **ComfyUI local**: `ComfyUiMediaProvider` (REST bare path `/prompt`, `/history`, `/view`, `/upload/image` + WebSocket `/ws?clientId=`) với progress thật, `MediaTask` tracking vào `mediaTasks/<id>.json`, output tải về và lưu vào `assets/`, generation node trên canvas tạo asset node có edge. Evidence: **không screenshot** — unit test fake HTTP + artifact generation thật (ảnh + task json + log).

## Technical Context

**Language/Version**: C# / .NET 10 — Core net10.0 thuần, UI Razor, App MAUI WinUI.
**Primary Dependencies**: `System.Net.Http.Json` (REST), `System.Net.WebSockets` (progress WS), `System.Text.Json`.
**Storage**: `mediaTasks/<id>.json` trong project; `assets/workflows/*.json` (workflow templates do user export từ ComfyUI); output media trong `assets/`.
**Testing**: xunit v3 — provider với **fake HttpMessageHandler** (mock /prompt + /history + /view) cho submit/poll/download; WS bằng fake channel.
**Target Platform**: Windows (chặn release); Linux best-effort.
**Project Type**: desktop-app (MAUI Blazor Hybrid).
**Performance Goals**: progress update mượt qua WS; output preview cap 25MB (giống M1).
**Constraints**: (1) **không screenshot**; (2) bare path `/prompt` (KHÔNG `/api/prompt` — local ComfyUI dùng bare path theo reviewer trước); (3) giữ one-way App → UI → Core; (4) docs Việt, code Anh + XML doc.
**Scale/Scope**: ~5 file Core (client, task model+store, provider) + Media.razor update + generation node widget + tests.

## Constitution Check

| Gate | Đánh giá |
|---|---|
| G1 — One-way ref | ✅ Core provider thuần; UI chỉ render |
| G2 — Core sạch, test được | ✅ provider test bằng fake handler |
| G3 — Ngôn ngữ | ✅ docs Việt, code Anh + XML doc |
| G4 — Test gate | ✅ unit test + acceptance với ComfyUI thật |
| G5 — Một nguồn plan | ✅ plan này (Spec Kit) |
| G6 — Thứ tự build | ✅ npm run build trước dotnet build |

**Kết quả**: PASS.

## Project Structure

### Source Code

```text
CreatorFlow.Core/
└── Media/
    ├── IMediaProvider.cs          # SubmitAsync/GetTaskAsync/DownloadAsync
    ├── MediaTask.cs               # { id, type, status, prompt, params, promptId, outputPaths[], errorMessage, createdUtc, updatedUtc }
    ├── MediaTaskStore.cs          # load/save/list mediaTasks/<id>.json
    ├── MediaTaskStatus.cs         # enum pending|running|done|error
    ├── ComfyUiClient.cs           # REST client: /prompt, /history, /view, /upload/image
    ├── ComfyUiMediaProvider.cs    # submit → promptId, WS progress → task updates, /view download
    └── WorkflowTemplates.cs       # load workflow JSON từ assets/workflows + điền params

CreatorFlow.Test/
└── ComfyUiClientTests.cs          # fake handler: /prompt, /history, /view

CreatorFlow.UI/Components/
├── Pages/
│   └── Media.razor                # real generation: submit, WS progress, preview, save to assets
└── Canvas/
    └── GenerationNodeWidget.razor # generation node trên canvas: prompt + Run + progress + output node
```

**Structure Decision**: provider/client/task model trong Core (test được bằng fake handler); Media page + generation node widget trong UI.

## Complexity Tracking

> Không có violation.
