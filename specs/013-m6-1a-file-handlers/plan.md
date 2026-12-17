# M6.1A Built-in File Handlers Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Thay extension switches bằng `IFileHandler` + registry cho built-in image/video/audio/text/Markdown mà chưa load third-party code.

**Architecture:** `CreatorFlow.PluginSdk` chứa contracts và `CanvasNodeType` giữ nguyên namespace. Core reference PluginSdk và cung cấp built-in handlers/registry; UI `Assets.razor` và `Canvas.razor` dùng `FilePreview` từ cùng nguồn.

**Tech Stack:** .NET 10/C#, Razor class library, xunit v3/MTP, bUnit, no new dependencies.

**Spec:** [spec.md](./spec.md) — design và 4 decisions đã được user duyệt 2026-12-17.

## Global Constraints

- PluginSdk net10 thuần, không MAUI/ASP.NET, không reference Core. `CanvasNodeType` giữ nguyên namespace `CreatorFlow.Core.Canvas`; Core reference PluginSdk.
- `IFileHandler.PreviewAsync(ITextFileReader files, string path, CancellationToken ct = default)`.
- `FilePreview(Path, Kind, NodeType, MimeType, TextContent, Error)` là record duy nhất cho previews.
- Text/Markdown preview cap 65,536 bytes; đọc tối đa 65,537, trả `Error=preview_too_large` và `TextContent=null`. Unknown extension: `Kind=Unsupported`, `NodeType=Image`, `Error=unsupported_extension`.
- Media previews giữ data URI và `PreviewMaxBytes = 25 MiB` hiện có. Không ALC, plugin marketplace, Razor plugin UI hoặc auto-expose cho agent/MCP.
- `WorkspaceFiles` implement `ITextFileReader.RootDirectory/OpenReadAsync` hiện có; no-escape/no-reparse guards không đổi. Built-in handlers và `FilePreview.Error` dùng exact allowlist từ spec; `.gif` cố ý là `unsupported_extension` (không thêm special case vào Razor hoặc mở rộng ngoài scope).
- Full old+new tests, npm, sequential Windows/Linux builds 0 errors; không merge/push nếu user chưa chọn.

## Review Focus

- Uppercase extension và unknown path → ordinal case-insensitive mapping và legacy fallback (T001).
- Text/Markdown 65,536 vs 65,537 bytes + UTF-8 BOM → bounded content/no raw path error (T001).
- `Assets.razor` hiển thị image/text/Markdown/unknown mà không extension switch riêng (T002).
- `Canvas.razor` import unknown giữ `CanvasNodeType.Image` theo legacy (T003).
- PluginSdk dependency inversion và public XML docs không reference Core (T001/T004).

---

### Task 1: PluginSdk và built-in handler registry

**Files:**
- Create: `CreatorFlow.PluginSdk/{CreatorFlow.PluginSdk.csproj,IFileHandler.cs,ITextFileReader.cs,FilePreview.cs,FilePreviewKind.cs}`
- Move: `CreatorFlow.Core/Canvas/CanvasNodeType.cs` → `CreatorFlow.PluginSdk/CanvasNodeType.cs` (namespace giữ nguyên)
- Create: `CreatorFlow.Core/FileHandlers/{FileHandlerRegistry,ImageFileHandler,VideoFileHandler,AudioFileHandler,TextFileHandler,UnsupportedFileHandler,BoundedTextPreview}.cs`
- Modify: `CreatorFlow.Core/{CreatorFlow.Core.csproj,Workspace/WorkspaceFiles.cs`, `CreatorFlow.slnx`
- Test: `CreatorFlow.Test/FileHandlers/FileHandlerRegistryTests.cs`

**Interfaces:**
- `IFileHandler`: `Id`, `Extensions`, `Kind`, `CanHandle(path)`, `PreviewAsync(ITextFileReader, path, ct)`.
- `ITextFileReader`: `RootDirectory`, `OpenReadAsync(path, ct)`.
- `FilePreview(Path, Kind, NodeType, MimeType, TextContent, Error)`.
- `FileHandlerRegistry.PreviewAsync(ITextFileReader files, string path, CancellationToken ct = default)`.

- [ ] **Step 1 — RED:** tests cho mọi built-in extension, uppercase, unknown fallback, `CanvasNodeType` mapping, MIME, text 65,536/65,537, BOM và no-escape/no-reparse.
- [ ] **Step 2 — implement:** PluginSdk/contracts, move enum without namespace change, built-ins + fallback + bounded text preview, Core reference và `WorkspaceFiles : ITextFileReader`.
- [ ] **Step 3 — focused GREEN:** `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj --filter "FullyQualifiedName~FileHandlerRegistryTests"`.
- [ ] **Step 4 — commit `feat(files): add plugin sdk and built-in handlers`.**

### Task 2: Assets page dùng registry

**Files:**
- Modify: `CreatorFlow.UI/Components/Pages/Assets.razor`
- Modify: `CreatorFlow.App/MauiProgram.cs`, `CreatorFlow.App.Linux/MauiProgram.cs`
- Test: `CreatorFlow.Test/FileHandlers/AssetsPageRenderingTests.cs`

**Interfaces:**
- `FileHandlerRegistry.PreviewAsync(ITextFileReader, path, ct)` từ T001.
- `FilePreview.Kind/NodeType/MimeType/TextContent/Error` cho card preview/fallback.

- [ ] **Step 1 — RED:** real project assets tests cho image, video/audio icon, bounded text/Markdown, uppercase và unknown fallback; không còn extension switch riêng.
- [ ] **Step 2 — implement:** Assets page resolve preview qua registry, giữ image data URI hiện có; `PreviewMaxBytes` chỉ thuộc Canvas (T003). Dùng `TextContent` cho text/Markdown và `Error` cho fallback. Đăng ký cùng `FileHandlerRegistry` singleton trong cả Windows/Linux DI.
- [ ] **Step 3 — focused GREEN:** registry + Assets rendering tests.
- [ ] **Step 4 — commit `feat(files): use handlers in asset library`.**

### Task 3: Canvas node mapping dùng registry

**Files:**
- Modify: `CreatorFlow.UI/Components/Pages/Canvas.razor`
- Test: `CreatorFlow.Test/FileHandlers/CanvasPageRenderingTests.cs`

**Interfaces:**
- `FilePreview.NodeType` từ T001; `CanvasStore.AddNode` và `PreviewMaxBytes = 25 MiB` giữ nguyên.

- [ ] **Step 1 — RED:** canvas import tests cho image/video/audio/text và unknown fallback `CanvasNodeType.Image`; `PreviewMaxBytes` không đổi.
- [ ] **Step 2 — implement:** thay `NodeTypeFor` bằng preview từ registry; giữ BuildAssetUrlsAsync/data URI và import flow hiện có.
- [ ] **Step 3 — focused GREEN + full DEFAULT:** canvas + registry suites, rồi `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj`.
- [ ] **Step 4 — commit `feat(files): use handlers for canvas node mapping`.**

### Task 4: Verification và convergence

**Files:**
- Modify: `specs/013-m6-1a-file-handlers/{tasks.md,checklists/requirements.md}`
- Create: `docs/reviews/2026-12-17-m6-1a-file-handlers-review.md`

- [ ] **Step 1:** focused suites → full DEFAULT → npm → sequential Windows/Linux builds 0 errors.
- [ ] **Step 2:** independent spec/security review cho dependency graph, bounded reads, fallback và public contract; fix Critical/Important bằng regression.
- [ ] **Step 3:** cập nhật final review, commit `docs(files): complete built-in handler review`; giữ M6.1B plugin loader và M6.2 previs ngoài scope, không merge/push nếu user chưa chọn.
