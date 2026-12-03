# Implementation Plan: M2 — AI Agent trên canvas

**Branch**: `005-m2-ai-agent` | **Date**: 2026-12-03 | **Spec**: [spec.md](./spec.md)

## Summary

Thêm **AI agent** cho CreatorFlow Personal: `AgentRuntime` (Core) quản lý chat session lưu file trong project, chat streaming với LLM local qua `Microsoft.Extensions.AI` + adapter OpenAI chính thức, tools `AIFunction` thao tác canvas/workspace/memory, UI panel chat trong trang canvas. Evidence: **không screenshot** — unit test tools/session + log chat thật với model local (artifact) + user xác nhận.

## Technical Context

**Language/Version**: C# / .NET 10 — Core net10.0 thuần, UI Razor, App MAUI WinUI.
**Primary Dependencies**: **`Microsoft.Extensions.AI` + `Microsoft.Extensions.AI.OpenAI`** (adapter chính thức cho OpenAI-compatible endpoints, hỗ trợ streaming + tool calling); `System.Text.Json` cho session/memory; `System.Net.Http` cho webFetch tùy chọn.
**Storage**: `agents/<id>.json` trong project (session), `memory.json` (ghi nhớ dài hạn), `settings.json` (đã có: llmBaseUrl/llmApiKey).
**Testing**: xunit v3 — tool functions (canvas/workspace/memory), session persistence, runtime với **fake IChatClient** (không cần model thật cho unit test); acceptance với model local thật của user (artifact log).
**Target Platform**: Windows (chặn release); Linux best-effort.
**Project Type**: desktop-app (MAUI Blazor Hybrid).
**Performance Goals**: streaming response mượt trong WebView; tool call xử lý < 1s (không tính thởi gian model).
**Constraints**: (1) **không screenshot**; (2) webFetch/webSearch **mặc định TẮT** — mọi acceptance phải chạy offline; (3) giữ one-way App → UI → Core; (4) docs Việt, code Anh + XML doc.
**Scale/Scope**: ~6 file Core (runtime, sessions, tools) + 1 chat panel + tests. Không sub-agent/automations/MCP.

## Constitution Check

| Gate | Đánh giá |
|---|---|
| G1 — One-way ref | ✅ Core runtime/tools thuần; UI chỉ render chat |
| G2 — Core sạch, test được | ✅ runtime test bằng fake IChatClient |
| G3 — Ngôn ngữ | ✅ docs Việt, code Anh + XML doc |
| G4 — Test gate | ✅ unit test + acceptance với model local thật |
| G5 — Một nguồn plan | ✅ plan này (Spec Kit) |
| G6 — Thứ tự build | ✅ npm run build trước dotnet build |

**Kết quả**: PASS.

## Project Structure

### Source Code

```text
CreatorFlow.Core/
└── Agents/
    ├── AgentSession.cs          # { id, title, createdUtc, messages[] }
    ├── AgentMessage.cs          # { role, content, timestampUtc }
    ├── AgentSessionStore.cs     # load/save/list/rename/delete agents/<id>.json
    ├── AgentRuntime.cs          # SendAsync: chat + streaming + lưu messages
    ├── CanvasTools.cs           # get_canvas_summary/create_text_node/update_text_node
    ├── WorkspaceTools.cs        # read/write_workspace_file
    └── MemoryTools.cs           # remember/recall (memory.json)

CreatorFlow.Test/
└── AgentTests.cs                # tools + session + runtime với fake IChatClient

CreatorFlow.UI/Components/
└── Canvas/
    └── AgentChat.razor          # panel chat trong trang canvas (sessions + streaming)
```

**Structure Decision**: `AgentRuntime` chỉ phụ thuộc `IChatClient` (abstraction) → test bằng fake; UI `AgentChat` dùng runtime thật với `AppSettings` cấu hình.

## Complexity Tracking

> Không có violation.
