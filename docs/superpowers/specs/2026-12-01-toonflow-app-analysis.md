# Phân tích repo Toonflow-app (HBAI-Ltd) — báo cáo tham khảo cho CreatorFlow

**Ngày:** 2026-12-01 | **Nguồn:** https://github.com/HBAI-Ltd/Toonflow-app (branch `master`, đọc qua GitHub API)
**Mục đích:** học tập kiến trúc & pattern để quyết định hướng làm bản Windows dùng cá nhân.

## 1. Tổng quan repo

| Hạng mục | Giá trị |
|---|---|
| Sản phẩm | Công cụ tạo **short drama / motion comic / video bằng AI**: viết kịch bản → phân cảnh (storyboard) → dựng cảnh 3D (previs) → sinh ảnh/video theo shot → dựng & xuất |
| Stars / Forks | **23.358★ / 4.270 forks** (rất phổ biến, cộng đồng lớn) |
| License | **MIT** (lịch sử: trước v1.0.8 AGPL, v1.0.8–v1.1.8 Apache-2.0 — chỉ bản mới mới là MIT) |
| Hoạt động | Rất sống: push gần nhất 27/11/2026; release đa nền tảng |
| Ngôn ngữ UI | **22 thứ tiếng, có sẵn Tiếng Việt** (`docs/readme/readmeVi.md`) |
| Kích thước | ~328MB repo (nhiều assets/docs) |
| Nền tảng | Windows (exe/NSIS + WebView2), macOS (pkg), Linux (deb), Android (apk), **Docker**, server tự host |

## 2. Năng lực sản phẩm chính

1. **Infinite canvas**: kịch bản, nhân vật, bối cảnh, video clip là các **node nối dây tái sử dụng** (vue-flow) — mô hình "node-based editor" giống LibTV/TapNow.
2. **AI Agent trên canvas**: đọc/ghi trực tiếp canvas, hỗ trợ **MCP + A2A**, sub-agent, team, delegation, automations (lên lịch), skills, memory.
3. **3D previs ("白模预演" / trumanMap)**: dán kịch bản → tự dựng cảnh 3D, sắp camera/blocking theo thoại, xem trước bằng Three.js; 64 bộ cảnh + 80.000 assets; export storyboard/4-view/video về canvas.
4. **Sinh media**: text→image, image→video, multi-reference; provider linh hoạt (online API, third-party, **local model, ComfyUI**); market plugin cài node/tool/skill.
5. **Workspace dạng file**: project = thư mục trong `data/workspaces/<project>`; editor rich-text (TipTap), quản lý assets, plugin market.
6. **Đa nền tảng**: client desktop + mobile (Android có backend local riêng, "device interconnect" nối về máy tính), web self-host port 3000 (không auth — hướng dẫn SSH tunnel/reverse proxy).

## 3. Kiến trúc (monorepo Bun workspaces)

```
Toonflow-app/
├── apps/
│   ├── web/           # Vue 3 + Vite SPA — toàn bộ UI (canvas, chat, editor)
│   ├── server/        # Express + Bun — API /api/*, phục vụ web tĩnh, agent runtime
│   ├── desktop/       # Electrobun shell + scripts build/sign/package + native helpers C#
│   ├── mobile/        # Android (Java/Kotlin) + server local
│   └── updateServer/  # server phát hành bản update
├── packages/
│   ├── nodes/ tools/ teams/ ext/         # PLUGIN thật (node canvas, tool agent, team, extension)
│   ├── nodeScaffold/ toolScaffold/       # khung plugin (host interface + build)
│   │   teamScaffold/ extScaffold/
│   ├── nodeShared/                       # code dùng chung giữa các plugin
│   ├── providers/ providerWeb/           # model providers (text/image/video)
│   ├── file/                             # fs primitives + writeAtomic (+ queue theo path)
│   ├── i18n/ modelIcons/ assets/         # i18n, icon model, asset helpers
│   ├── mcp/                              # MCP server
│   ├── ffmpeg/ asr/                      # media + speech-to-text
│   └── multiTenant/                      # SaaS multi-tenant (KHÔNG cần cho cá nhân)
└── data/workspaces/    # dữ liệu project dạng file (gitignored)
```

### Stack chính

- **Runtime:** Bun 1.4.5 + TypeScript, ESM.
- **Frontend:** Vue 3 + Vite 8 + Pinia (+persistedstate) + **@vue-flow** (canvas) + dockview-vue (layout) + TipTap (rich text) + Three.js (3D) + Element Plus + TDesign chat + axios + eventsource.
- **Server:** Express trên Bun; `createApp()` tái dùng được **in-process trong desktop** (không cần cluster); static web root + API cùng port 3000.
- **Desktop:** **Electrobun** (không phải Electron); Windows cần **WebView2**; installer NSIS; native helper viết bằng **C#** (`runtimeDownloader.cs`, `updateHelper.cs`, `protocolLauncher.cs`, `checkRunning.cs`) — auto-update, single-instance, protocol `toonflow://`.
- **Agent core:** `@earendil-works/pi-agent-core` + `pi-coding-agent` (có patch riêng) + hệ thống tools/skills/teams tự xây.
- **Media:** FFmpeg bundle sẵn (cả trong Docker image).

### Server — các quy ước đáng học

- **Một route một file** (`routes/settings/get.ts` ↔ `GET /api/settings/get`); `core.ts` quét `routes/**/*.ts` sinh `router.ts` tự động (không sửa tay, chạy `bun run routes`).
- Validate bằng **Zod** (`validateFields`), response thống nhất `{ code, data, message }`, error middleware tập trung.
- Config: **một instance `conf`** duy nhất → `data/settings.json` (mode 0600), full-overwrite (không merge).
- **Mọi thao tác file đi qua `@toonflow/file`** (atomic write, exclusive create, queue theo path); frontend dùng `useWorkspaceFiles()` thống nhất (không rải axios).
- Không viết test module trong repo (QA thủ công + typecheck + build) — quan điểm "verification thực tế, không ảo".
- Minimalism (ACT): ưu tiên code ít nhất, không trừu tượng hóa khi chưa cần, không thêm dependency tùy tiện.

### Agent runtime (`apps/server/src/agent/`)

`runtime/`: sessions (39KB), requests (26KB), index (38KB) — vòng đời agent; `plan/goal/schedule/automations/delegation/subAgent/agentTeam`; `tools/`: memory, report, pluginMarket, subAgent, automation, agentTeam; `teams/` + `teams/remote.ts` (agent từ xa); `a2a/` (agent-to-agent protocol); `skills/`; `bridge/` (canvas + question cho UI); `mentionFiles/mentionSources` (@ tham chiếu assets).

## 4. Điểm mạnh đáng học cho CreatorFlow

1. **Workspace dạng file + atomic write** — đơn giản, dễ backup/sync, không cần DB cho cá nhân.
2. **Plugin scaffold rõ ràng** (`nodeScaffold`/`toolScaffold` + `nodeShared`) — tách "khung host" khỏi "plugin thật", build riêng từng plugin, cài qua market.
3. **Một route một file + router sinh tự động** — ít boilerplate, dễ điều hướng codebase lớn.
4. **Một cổng vào file/config duy nhất** — tránh rải rác fs/axios, dễ kiểm soát ghi đè/atomic.
5. **Server nhúng in-process vào desktop** — cùng một `createApp` chạy standalone lẫn trong shell; đây chính là cách Toonflow làm "local-first".
6. **Mô hình canvas node + asset reference (@)** — cách biểu diễn quan hệ kịch bản→nhân vật→bối cảnh→shot→video.
7. **Đóng gói desktop thực chiến**: NSIS + WebView2 check + auto-update + native helpers C# (rất sát thế giới .NET của mình).
8. **Không cần multiTenant cho cá nhân** — phần SaaS tách riêng thành `packages/multiTenant`, có thể bỏ qua hoàn toàn.

## 5. So sánh với CreatorFlow hiện tại

| | Toonflow | CreatorFlow |
|---|---|---|
| Stack | Bun + TS + Vue 3 + Express | .NET 10 + C# + Blazor (MAUI Hybrid) |
| Shell | Electrobun + WebView2 | MAUI WinUI (+GTK4 Linux vừa xong) |
| UI | SPA phức tạp (canvas, dockview, 3D) | RCL Razor + Tailwind (đang skeleton) |
| Dữ liệu | File workspaces + settings.json | Chưa có |
| Agent | Runtime riêng (pi-agent-core + tools/teams) | Chưa có |
| Plugin | Scaffolds + market | Chưa có |

→ **Khác stack hoàn toàn.** "Học tập" nên là học **kiến trúc & pattern**, không phải port code (trừ khi quyết định fork/self-host).

## 6. Đánh giá cho mục tiêu "bản dùng cá nhân"

- Toonflow **đã có bản Windows + tiếng Việt + tự host + model tự chọn/ComfyUI + MIT** → dùng cá nhân gần như **không cần làm gì thêm** ngoài cài đặt + cấu hình API key/model.
- Xây lại tương đương bằng .NET = khối lượng rất lớn (canvas node-editor, agent runtime, 3D previs, plugin system, providers, packaging) — không thực tế cho bản cá nhân nếu mục tiêu là **dùng**, không phải **nghiên cứu**.
- Các hướng hợp lý hơn: **(a)** dùng trực tiếp upstream + cấu hình cá nhân (rẻ nhất); **(b)** fork và cắt/tùy biến cho cá nhân (giữ được toàn bộ tính năng); **(c)** xây app mới trong CreatorFlow theo pattern của Toonflow nhưng **phạm vi nhỏ hơn nhiều** (chỉ phần mình thật sự cần).

## 7. Rủi ro/lưu ý

- Repo lớn, nhiều thành phần; build cần Bun 1.4.5 đúng version; Windows client cần WebView2.
- API không auth — khi tự host phải tự chặn port/SSH tunnel (tài liệu đã ghi rõ).
- Sponsor/provider là dịch vụ Trung Quốc; dùng cá nhân nên chọn provider phù hợp (hoặc local model/ComfyUI).
- Phần multiTenant/OSS/cloud phức tạp, không cần thiết cho cá nhân — tránh đụng vào.
