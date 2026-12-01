# Data Model: Personal Workspace (M0)

**Feature**: 002-personal-workspace | **Date**: 2026-12-01

## Entities

### `IWorkspaceFiles` (per-project file service)

Root = thư mục project. Mọi path tham số là **relative trong project**.

| Method | Hành vi |
|---|---|
| `Task<IReadOnlyList<WorkspaceEntry>> List(string path = "")` | Liệt 1 cấp: `{ name, path, type(file|directory), size? }` |
| `Task<byte[]> Read(string path)` | Đọc nhị phân |
| `Task<string> ReadText(string path)` | UTF-8 |
| `Task<T?> ReadJson<T>(string path)` | Parse JSON (không validate schema) |
| `Task Write(string path, byte[] content, bool exclusive = false)` | Atomic write; exclusive = CreateNew |
| `Task WriteText(string path, string content, bool exclusive = false)` | UTF-8 |
| `Task WriteJson<T>(string path, T data, bool exclusive = false)` | Indented JSON, atomic |
| `Task Rename(string path, string target)` | Đổi tên/move trong workspace; target tồn tại → lỗi |
| `Task Remove(string path, bool recursive = false)` | Xóa file/thư mục rỗng; recursive cho phép xóa cây |
| `Task Mkdir(string path)` | Tạo thư mục (parent phải tồn tại) |

**Validation (mọi method)**: path rỗng cho List là hợp lệ (root); path chứa `..`, rooted, hoặc full-path ra ngoài root → `ArgumentException`/`UnauthorizedAccessException`.

### `WorkspaceService`

| Method | Hành vi |
|---|---|
| `IReadOnlyList<string> ListProjects()` | Tên thư mục con trong workspaces root |
| `IWorkspaceFiles CreateProject(string name)` | Validate + tạo thư mục + trả service root tại project |
| `IWorkspaceFiles OpenProject(string name)` | Mở project đã có (throw nếu không tồn tại) |

**Validate tên**: không rỗng, không chứa `<>:"/\|?*` và ký tự điều khiển, không kết thúc bằng dấu chấm/khoảng trắng (Windows), độ dài ≤ 100; trùng → `InvalidOperationException` (không ghi đè).

### `AppSettings`

```csharp
class AppSettings {
  string Language = "vi";
  List<ProviderConfig> Providers = [];
}
class ProviderConfig {
  string Id = "";        // "unsloth", "lmstudio", "comfyui-local"…
  string Kind = "";      // "openai-compatible" | "comfyui"
  string BaseUrl = "";
  string? ApiKey;        // optional (local thường không cần)
}
```

### `SettingsService`

- `AppSettings Current { get; }` (singleton in-memory)
- `Task Load()` — đọc khi start; file hỏng → default + rename file hỏng thành `.corrupt-*`
- `Task Save(AppSettings)` — full overwrite atomic

## Relationships

```
WorkspaceService ──tạo/mở──► IWorkspaceFiles(root=project)
                                   │ dùng bởi
        ┌──────────────────────────┼─────────────────────────┐
   ProjectFiles.razor       (phase sau: Canvas, Agents, Media, Timeline)
SettingsService (singleton) ──► settings.json (app-level, ngoài project)
```
