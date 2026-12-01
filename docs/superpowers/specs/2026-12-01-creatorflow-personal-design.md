# Design — CreatorFlow Personal: rebuild Toonflow bằng .NET (local-first)

- **Ngày:** 2026-12-01
- **Trạng thái:** draft v1 — chờ builder check + approval
- **Hướng đã chốt với user:** Hướng 1 — rebuild full .NET (không hybrid, không fork)
- **Phạm vi:** A–H của Toonflow (trừ multiTenant SaaS), theo **lộ trình nhiều giai đoạn**
- **Tham khảo:** `docs/superpowers/specs/2026-12-01-toonflow-app-analysis.md`

## 1. Intent & lý do

CreatorFlow Personal là app **Windows (.NET 10, MAUI Blazor Hybrid)** cho mục đích cá nhân, học theo Toonflow: viết kịch bản → storyboard trên **infinite canvas** → **AI agent** hỗ trợ → **sinh ảnh/video** → xuất phim. Khác biệt cốt lõi: **local-first** — mọi thứ chạy trên máy user, dữ liệu dạng file, model local, không phụ thuộc cloud/SaaS.

## 2. Providers đã chốt (research 2026-12-01)

### LLM (text) — local OpenAI-compatible

Một client duy nhất nói **OpenAI-compatible HTTP** (`/v1/chat/completions`, `/v1/models`, streaming, tool calling), cấu hình `baseUrl` + optional `apiKey`:

| Server | Base URL mặc định | Ghi chú |
|---|---|---|
| **Unsloth Studio** | `http://localhost:8000` hoặc `:8888` | Key `sk-unsloth-…` (Settings → API); có sẵn `/v1/chat/completions`, `/v1/responses`, **Anthropic `/v1/messages`**; tool calling tự chữa, web search, code exec |
| LM Studio | `http://localhost:1234/v1` | Không cần key |
| Ollama | `http://localhost:11434/v1` | Không cần key |
| llama.cpp (`llama-server`) | `http://localhost:8080/v1` | Optional `--api-key` |

### Ảnh/Video — ComfyUI (primary)

ComfyUI chạy local `http://127.0.0.1:8188`, REST + WebSocket (docs Comfy-Org):

- `POST /api/prompt` — submit **workflow JSON dạng API** (`{ "<nodeId>": { "class_type": ..., "inputs": {...} } }`) → trả `prompt_id` + vị trí queue; có `client_id` để nhận progress riêng.
- `GET /api/prompt` — trạng thái queue; `/history` — kết quả theo `prompt_id`; `/view` — tải file output (ảnh/video); `/upload` — upload ảnh input.
- **`GET /ws?clientId=…`** — WebSocket progress: `status`, `execution_start`, `executing`, `progress` (step N/M), `executed`, `execution_success`, `execution_error`.
- Lưu ý: local ComfyUI dùng **bare path** `/prompt`, `/history`, `/view`, `/upload/image`, `/ws` (docs local Server Routes); các route `/api/...` thuộc tài liệu Cloud/API khác — adapter phải bắt đầu từ local API thực tế, không hard-code giả định `/api`.
- Raw API **không cam kết tương thích giữa các release** → provider phải có lớp adapter riêng.
- Workflow template (text→image, image→image, text→video Wan/LTXV…) là **JSON lấy từ ComfyUI "Export API"**, lưu trong workspace/assets; app điền tham số vào node inputs.

### Unsloth cho diffusion?

Unsloth Studio đã có tài liệu diffusion API (`/v1/images/generations`, `/v1/videos`) — có thể làm provider phụ ở phase sau. Quyết định vẫn: **ComfyUI = primary cho ảnh/video** (workflow tùy biến mạnh, docs local rõ).

### MCP

User cho phép "API hoặc MCP". Thiết kế: **REST trước** (đơn giản, docs rõ), MCP ở 2 vai trò tùy chọn ở phase nâng cao:
- **Client:** agent của mình gọi tool MCP bên ngoài (nếu user cài ComfyUI-MCP server…).
- **Server:** expose tool của CreatorFlow cho app khác — dùng **C# MCP SDK chính thức** (`ModelContextProtocol`).

## 3. Goals / Non-goals / Anti-goals

**Goals**
1. App Windows chạy được **toàn bộ workflow cá nhân**: workspace → canvas → agent → media → **timeline → export MP4**.
2. Local-first: dữ liệu file trong `data/workspaces/<project>`; model local; offline được (ngoại trừ tool online tùy chọn như webSearch/webFetch và model cloud nếu user tự thêm).
3. Kiến trúc đủ để mở rộng tới D (3D previs) và C/G nâng cao mà **không phải viết lại**.
4. Mỗi phase có evidence chạy thật (theo AGENTS.md — không đánh dấu xong khi chưa kiểm chứng). **Chuẩn evidence (user chốt 2026-12-01): KHÔNG chụp screenshot** (tốn thời gian + dễ vướng phần mềm bảo mật). Thay bằng: test suite pass, log build/run, **file artifact kiểm chứng được** (canvas.json, ảnh/MP4 sinh ra, MP4 mở được), và xác nhận trực tiếp của user khi cần kiểm tra trực quan.

**Non-goals (v1)**
- Multi-tenant/SaaS, tài khoản, OSS/cloud DB.
- Mobile, device interconnect, plugin **market online**.
- Port nguyên code TypeScript của Toonflow (chỉ học **pattern**).
- Timeline nâng cao: transition phức tạp, subtitle editor, multi-track audio mixing chuyên sâu (v1 = ghép shot theo thứ tự + 1 audio track cơ bản).
- Chạy automation khi app đã đóng (Windows service/scheduled task) — v1 automation chỉ trong app.
- Plugin có UI Razor riêng — v1 plugin chỉ logic + schema (renderer built-in).
- Quản lý cài đặt/runtime/model của ComfyUI — v1 chỉ kết nối ComfyUI user đã cài.

**Anti-goals**
- "Rebuild một lần xong hết A–H" — không khả thi; phải theo lộ trình.
- UI web chạy riêng ngoài app (app là desktop Blazor Hybrid, không phải web host).
- Tự viết canvas/3D engine từ số 0 khi đã có thư viện.

## 4. Constraints

- Giữ kiến trúc hiện có: `App (MAUI) → UI (RCL) → Core`, `App.Linux`, `Test → Core`; Core **không** reference MAUI/ASP.NET.
- .NET 10 + C# + Blazor; `App` WinUI là target chính, `App.Linux` giữ parity ở mức khả dụng.
- Thư viện JS dùng qua **JS interop** được, nhưng **không kéo framework JS lớn** (React/Vue) vào app — giữ Blazor là chủ.
- Docs/plan tiếng Việt; identifier tiếng Anh + XML doc comment.

## 5. Kiến trúc thiết kế

### 5.1 Solution layout

```
CreatorFlow.App / .App.Linux   # shells (đã có)
CreatorFlow.UI                 # Razor components + vite assets (đã có)
CreatorFlow.Core               # domain + services (MỞ RỘNG theo module)
  ├── Workspace/               # project, file service, settings
  ├── Canvas/                  # node/edge model, asset model, canvas JSON
  ├── Agents/                  # chat sessions, tools, runtime (IChatClient)
  ├── Providers/               # LLM client, ComfyUI client, media tasks
  ├── Media/                   # workflow templates, export, ffmpeg helpers
  ├── Previs/                  # (phase D) scene/shot/blocking model
  └── Plugins/                 # (phase G) plugin manifest/loader
CreatorFlow.Test               # xunit cho từng module
```

Một `Core` duy nhất chia theo **feature folder** (tránh project sprawl); tách project khi một module đủ lớn (vd. `CreatorFlow.PluginSdk` ở phase G).

### 5.2 Workspace (A)

- Project = thư mục trong `data/workspaces/<tên>` (dev) / `%AppData%/CreatorFlow/workspaces` (đóng gói).
- **`IWorkspaceFiles`** (Core): list/read/write/rename/remove/mkdir, **atomic write** (tmp+rename), exclusive create, path guard (không ra khỏi workspace) — học `@toonflow/file` + `useWorkspaceFiles`.
- `settings.json` cho app-level (providers, model, language); project-level: `canvas.json` (node/edge), `agents/<session>.json`, `assets/`.
- Một instance `AppSettings` (singleton) — full overwrite, không merge.

### 5.3 Canvas (B)

- **Model trong Core**: `CanvasDocument { id, nodes[], edges[] }`; node = `{ id, type, x, y, data }`; type: `text|image|video|audio|imageGeneration|videoGeneration|audioGeneration|frameAnalysis|previs`.
- **UI**: cần node editor có zoom/pan/link/minimap. Lựa chọn theo thứ tự:
  1. **Z.Blazor.Diagrams** — diagram lib **thuần Blazor** (nodes/ports/links/zoom/pan, groups, minimap qua extension), không cần framework JS → giữ Blazor là chủ.
  2. Fallback: **Drawflow** (vanilla JS nhỏ) qua JS interop nếu Z.Blazor.Diagrams thiếu tính năng.
  3. Tuyệt đối tránh tự viết engine và tránh kéo React/Vue.
- Asset (ảnh/video/audio) = file trong `assets/`, node tham chiếu bằng relative path; preview bằng `<img>/<video>`; player cơ bản.
- Auto-layout: dagre (JS, interop nhỏ) hoặc layout đơn giản trong Core (grid) — quyết ở phase B.

### 5.4 Agent (C)

- **`Microsoft.Extensions.AI` (`IChatClient`)** làm abstraction text-model: implementation `OpenAiCompatibleChatClient` (HttpClient + SSE streaming + tool calling) trỏ vào Unsloth/LM Studio/Ollama/llama.cpp.
- **Session** = file `agents/<id>.json` (messages, model, created, tools state); nhiều phiên, rename/branch/stop.
- **Tools** = class .NET với `[Description]` → `AIFunction`: `canvas`, `workspace`, `webFetch`, `webSearch`, `memory`, `report`, `askUser`… (phase C cơ bản); sub-agent/delegation/automations/skills ở phase nâng cao.
- **MCP**: client+server bằng C# MCP SDK chính thức (phase nâng cao); A2A để sau (không cam kết v1).
- Streaming chat trong Blazor (SSE → `IAsyncEnumerable`), tool call → thực thi .NET → trả kết quả vào stream.

### 5.5 Media (E + B generation nodes)

- `IMediaProvider` (text→image, image→image, text→video, image→video): `SubmitAsync(workflow) → taskId`, `TaskStatus`, `DownloadAsync`.
- **`ComfyUiProvider`**: REST + WS client (section 2), workflow template JSON trong `assets/workflows/` (text2img, img2img, text2video), tham số điền từ node.
- Task = file `mediaTasks/<id>.json` (pending/running/done/error + output paths) để app khôi phục khi mở lại.
- FFmpeg (nếu cần ghép/tách audio/export) — process wrapper, binary do user cài (hiển thị hướng dẫn nếu thiếu).

### 5.6 Timeline & export MP4 (đã chốt với user — v1 bắt buộc)

- **`TimelineDocument`** (Core): `tracks[]` (1 video track + 1 audio track) với `clips[]` = `{ assetPath, start, duration, order }`; shot từ canvas/generation kéo vào timeline.
- Preview: play tuần tự các clip theo `order` (player cơ bản, không cần scrubbing chính xác frame ở v1).
- **Export MP4**: FFmpeg concat theo thứ tự + mux audio track nếu có (re-encode khi codec lệch nhau); task export có progress, file ra `exports/<timestamp>.mp4`.
- Acceptance: từ ≥2 shot (ảnh→video clip hoặc video có sẵn) xuất được **1 file MP4 đúng thứ tự**, có/không audio; mở lại project vẫn thấy timeline.

### 5.7 3D previs (D — phase sau)

- **Three.js qua JS interop** (giống Toonflow) load theo scene JSON; scene/shot/blocking model trong `Core/Previs`.
- Phạm vi tối thiểu khả dụng: dựng scene từ mô tả, đặt camera theo shot, play blocking theo thoại, export ảnh storyboard. Không nhắm 64 bộ cảnh/80k assets của Toonflow — dùng asset do user cung cấp + vài bộ mẫu.

### 5.7 Plugins (G — phase sau)

- Plugin = **.NET assembly + `plugin.json`** (id, version, nodes, tools, i18n), load bằng `AssemblyLoadContext` (collectible), interface từ `CreatorFlow.PluginSdk` (tách project khi tới phase).
- Cài từ **thư mục local** (`plugins/`) trước; market online = non-goal v1.
- Ext file handler (image/md/media/txt/canvasNode) làm sẵn dạng built-in theo cùng interface.

### 5.8 Desktop (H)

- Single-instance (Mutex + named pipe), protocol `creatorflow://` (mở project), auto-start tùy chọn.
- Đóng gói: MSIX/NSIS + auto-update (phase cuối); `App.Linux` giữ chạy được (không cam kết đủ tính năng 3D).

## 6. Lộ trình (mỗi phase = 1 Spec Kit feature riêng, có evidence)

| Phase | Nội dung | Nghĩa là xong khi |
|---|---|---|
| **M0 — Workspace** | A: project/file service/settings, mở-tạo project, file tree | Tạo project mới, ghi-đọc file atomic, settings lưu; test Core + app mở được project |
| **M1 — Canvas cơ bản** | B: node text/image/video/audio, edges, zoom/pan/link, asset library | Kéo-thả node, nối dây, preview asset, lưu/mở canvas.json |
| **M2 — Agent cơ bản** | C: chat session trên canvas, LLM local, tools (canvas/workspace/webFetch/webSearch/memory) | Chat với model local (Unsloth/LM Studio), agent tạo/sửa được node trên canvas |
| **M3 — Media generation** | E: ComfyUI provider + imageGeneration/videoGeneration nodes + task tracking | Sinh ảnh từ text bằng ComfyUI local, xem progress, lưu vào assets; video nếu model có sẵn |
| **M4 — Timeline & export** | Timeline model, preview, ghép shot + audio → MP4 | Từ ≥2 shot xuất được 1 MP4 đúng thứ tự, mở lại project thấy timeline |
| **M5 — Agent nâng cao** | C: sub-agent, storyboard flow, automations (chỉ trong app), skills, MCP | Agent tự chia shot từ kịch bản; automation chạy theo lịch khi app đang mở |
| **M6 — Plugins + Previs** | G: plugin loader local (logic+schema) + ext built-in; D: 3D previs tối thiểu | Cài plugin từ folder; dựng scene 3D đơn giản + play blocking |
| **M7 — Đóng gói & polish** | H: single-instance, protocol, auto-update, i18n; Linux best-effort | Bản cài Windows tự update, mở project từ protocol |

Mỗi phase: Spec Kit spec/plan/tasks riêng → Superpowers triển khai → evidence → convergence (đúng workflow AGENTS.md).

## 7. Risks

| Risk | Xử lý |
|---|---|
| Phạm vi A–H quá lớn cho một người | Lộ trình M0–M6, mỗi phase dùng được; không hứa "xong hết" |
| Canvas lib (Z.Blazor.Diagrams) thiếu tính năng | Spike sớm ở M1; fallback Drawflow interop |
| Model local tool-calling kém | Chọn model khuyến nghị (Unsloth self-healing); prompt/tools schema đơn giản; test bằng model thật của user |
| ComfyUI API drift giữa release | Adapter riêng + pin version ComfyUI khi viết docs; workflow JSON export từ chính bản user cài |
| 3D previs phức tạp | Scope tối thiểu; Three.js sẵn có; có thể tách thành feature riêng sau M5 |
| Plugin thực thi code không an toàn | Plugin local do user tự cài; sandbox (nếu có) ở phase nâng cao, cảnh báo rõ |
| FFmpeg thiếu trên máy user | Detect + hướng dẫn cài; không bundle trong v1 |

## 8. Quyết định sau builder check (2026-12-01)

**User chốt:**
- **Export phim:** v1 **bắt buộc MP4 timeline** (nhiều shot theo thứ tự + audio cơ bản) → thêm mục 5.6 và phase M4.

**Builder tự quyết (có thể override):**
- **ComfyUI responsibility:** chỉ kết nối ComfyUI user đã cài/cấu hình; ship 1–2 workflow template known-good + hướng dẫn; **không** làm runtime/model manager.
- **Automation:** chỉ chạy trong app (không Windows service khi app đóng).
- **Plugin:** chỉ logic + schema, **không** UI Razor riêng (renderer built-in).
- **webSearch/webFetch:** tool online **tùy chọn** — acceptance M2 phải pass offline (không cần search provider).
- **Release:** GitHub Releases + NSIS (AppInstaller feed để sau); không yêu cầu cert trả phí (self-sign tùy chọn).
- **Linux parity:** Windows chặn release; Linux best-effort kiểm tra định kỳ.

**Sửa theo kiểm chứng của reviewer:**
- ComfyUI local = bare path (không phải `/api/...`).
- Unsloth diffusion API đã có tài liệu → có thể làm provider phụ sau.
- `Z.Blazor.Diagrams` 3.0.5 có target `net10.0` (đủ tính năng M1 trên danh mục — cần spike hiệu năng trong WebView).
- `Microsoft.Extensions.AI` có `IChatClient` + `AIFunctionFactory` + `FunctionInvokingChatClient` + adapter `Microsoft.Extensions.AI.OpenAI` → **dùng adapter chính thức thay vì tự viết client** khi phù hợp.
- MCP SDK: `ModelContextProtocol` (+ `.Core`, `.AspNetCore`).

## 9. Còn để builder quyết ở từng phase

- Version cụ thể của từng thư viện (Z.Blazor.Diagrams, MCP SDK, Microsoft.Extensions.AI).
- UI/UX chi tiết từng màn hình (sẽ dùng frontend-design skill khi cần).
- Model mặc định gợi ý cho agent + video (tùy GPU của user).
- Định dạng JSON canvas/agents chi tiết (thiết kế trong spec từng phase).
