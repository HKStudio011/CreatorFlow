# M6.1A — Built-in File Handlers & PluginSdk Design Spec

## Intent

Xây extension seam đầu tiên cho M6 mà chưa load code bên thứ ba: preview và canvas node mapping cho image/video/audio/text/Markdown đi qua cùng `IFileHandler` và `FileHandlerRegistry`. Đây là nền để M6.1B dùng lại contract thay vì hard-code file extensions.

## User decisions

- Thứ tự đã chọn: **built-in handlers → plugin loader → previs**.
- `CreatorFlow.PluginSdk` là project net10 thuần chứa contracts, không MAUI/ASP.NET/IO side effects.
- Không AssemblyLoadContext, plugin marketplace, Razor plugin UI, auto-load hoặc auto-expose cho agent/MCP trong M6.1A.
- Built-in handlers giữ nguyên extension allowlist hiện có và thêm `.txt`, `.md`, `.markdown`; comparison là ordinal case-insensitive. **`.gif` cố ý nằm ngoài allowlist và trả `unsupported_extension` thay vì render image**, giữ đúng extension set đã duyệt.
- Text preview giới hạn **65,536 bytes**, đọc tối đa 65,537 và trả `Error=preview_too_large` khi vượt giới hạn; media preview giữ nguyên cơ chế data URI và `PreviewMaxBytes = 25 MiB` hiện có trên Canvas.
- Evidence bằng real sample files/previews và tests, không yêu cầu screenshots.

## Approaches

- **A — Registry + built-in handlers trước (chọn):** chứng minh interface qua use cases thật trước khi plugin loader.
- **B — ALC trước:** loại vì mở trust boundary trước khi biết handler contract cần gì.
- **C — Previs trước:** loại theo thứ tự user đã chọn, vẫn là M6.2 sau khi handler/plugin seam sẵn sàng.

## Functional requirements

### FR-001 — PluginSdk contracts

Project mới `CreatorFlow.PluginSdk` chỉ chứa:

- `IFileHandler`
  - `string Id { get; }`
  - `IReadOnlyCollection<string> Extensions { get; }`
  - `FilePreviewKind Kind { get; }`
  - `bool CanHandle(string path)`
  - `Task<FilePreview> PreviewAsync(ITextFileReader files, string path, CancellationToken ct = default)`
- `FilePreviewKind { Image, Video, Audio, Text, Markdown, Unsupported }`
- `FilePreview`
  - `string Path`
  - `FilePreviewKind Kind`
  - `CanvasNodeType NodeType` (image→Image, video→Video, audio→Audio, text/Markdown→Text)
  - `string? MimeType`
  - `string? TextContent`
  - `string? Error`

`ITextFileReader` cũng nằm trong PluginSdk và chỉ phục vụ bounded text preview:
- `string RootDirectory { get; }`
- `Task<Stream> OpenReadAsync(string path, CancellationToken ct = default)`

`WorkspaceFiles` implement `ITextFileReader` bằng `RootDirectory` và `OpenReadAsync` hiện có, nên no-escape/no-reparse guards vẫn đi qua cùng implementation. PluginSdk **không reference Core**; text handler chỉ phụ thuộc abstraction này thay vì `IWorkspaceFiles` từ Core.

`CanvasNodeType` được chuyển sang `CreatorFlow.PluginSdk` nhưng **giữ nguyên namespace `CreatorFlow.Core.Canvas`**, nên public API/callers không đổi. `CreatorFlow.Core` reference `CreatorFlow.PluginSdk`; PluginSdk không reference Core.

### FR-002 — Built-in handlers và registry

- `FileHandlerRegistry` trong Core nhận `IEnumerable<IFileHandler>? handlers = null`; null dùng built-ins theo thứ tự image, video, audio, Markdown, text, unsupported fallback.
- `ImageFileHandler`: `.png`, `.jpg`, `.jpeg`, `.webp`, `.bmp`.
- `VideoFileHandler`: `.mp4`, `.webm`, `.mov`, `.mkv`.
- `AudioFileHandler`: `.mp3`, `.wav`, `.ogg`, `.m4a`, `.flac`.
- `MarkdownFileHandler`: `.md`, `.markdown`.
- `TextFileHandler`: `.txt`.
- Mỗi handler có stable ID, kind, MIME type phù hợp và map đúng `CanvasNodeType`.
- `FileHandlerRegistry.GetHandler(path)` chọn handler theo extension hoặc fallback unsupported; không exception cho unsupported path.
- Text/Markdown preview dùng cùng bounded reader, UTF-8/BOM handling và workspace no-escape/no-reparse guards. Oversize không tạo preview content và trả `Error=preview_too_large` với `TextContent=null`, giữ nguyên `Kind=Text|Markdown`.
- `FilePreview` cho unknown extension có `Kind=Unsupported`, `NodeType=Image` theo legacy, `Error=unsupported_extension`, `TextContent=null`. Text/Markdown oversize giữ `Kind=Text|Markdown`, `Error=preview_too_large`, `TextContent=null`; không xóa asset/node và không đổi fallback unknown thành Text.

### FR-003 — Assets integration

- `CreatorFlow.UI/Components/Pages/Assets.razor` dùng `FileHandlerRegistry` cho kind/icon/preview thay vì switch extension riêng. Image giữ preview data URI hiện có; video/audio dùng metadata/path; text/Markdown có thêm bounded text preview.
- `CreatorFlow.UI/Components/Pages/Canvas.razor` cũng dùng `FilePreview.NodeType` từ registry cho `NodeTypeFor` và import hiện có. Unknown extension tiếp tục map `CanvasNodeType.Image` theo legacy; không thêm add-node flow mới.
- Unsupported file vẫn có fallback row rõ ràng, không crash preview/canvas.
- Không thay đổi agent/delegation/media/timeline/MCP policy hoặc control-plane guards.

### FR-004 — Verification

- Unit tests cho mọi built-in extension, uppercase variants, unknown paths, mapping, unsupported fallback và text oversize/UTF-8/BOM.
- Real sample PNG + text + Markdown preview tests qua `WorkspaceFiles`.
- Focused registry/UI tests, full old+new tests, npm and sequential Windows/Linux builds 0 errors.
- Independent spec/security review cho path guards, bounded reads, fallback và public contract stability.

## Non-goals

- Assembly loading, third-party plugin execution, sandbox model, plugin permissions UI, 3D/previs, online marketplace, Razor plugin renderers, new dependencies.
- Không thêm video-generation/model support và không thay đổi `MediaAssetKind` hiện có.

## Acceptance matrix

| Hạng mục | PASS yêu cầu |
|---|---|
| Contracts | `CreatorFlow.PluginSdk` net10 thuần, no MAUI/ASP.NET và stable public XML docs |
| Built-ins | Tất cả extensions map đúng kind/node/MIME, uppercase và unknown fallback |
| Text/Markdown | Bounded UTF-8/BOM preview, 65,536 pass / 65,537 trả `Error=preview_too_large` sanitized |
| Assets UI | Không còn extension switch riêng; image/text/Markdown preview và fallback dùng registry |
| Verification | Focused/full tests, npm/builds, independent review clean |
