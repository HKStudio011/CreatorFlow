# Specification Quality Checklist: M6.1A Built-in File Handlers

## Content Quality

- [x] `IFileHandler`, `ITextFileReader`, `FilePreview` và `CanvasNodeType` contracts rõ ràng
- [x] PluginSdk không reference Core; Core reference PluginSdk
- [x] Built-in extension allowlist, fallback và bounded text preview có exact values
- [x] `Assets.razor` và `Canvas.razor` cùng dùng registry, không add-node flow mới

## Requirement Completeness

- [x] Không còn `[NEEDS CLARIFICATION]`
- [x] `CanvasNodeType` giữ nguyên namespace và public API/callers
- [x] Text 65,536/65,537 và UTF-8/BOM/no-escape/no-reparse được kiểm tra
- [x] Unknown extension giữ `CanvasNodeType.Image`; oversize text giữ kind và `Error=preview_too_large`
- [x] Media previews giữ data URI và `PreviewMaxBytes = 25 MiB`
- [x] Non-goals: ALC, third-party plugin execution, marketplace, 3D/previs, new dependencies

## Feature Readiness

- [x] Functional requirements có exact files, interfaces và owning tasks
- [x] Full old+new tests/npm/sequential builds là exit gates
- [x] Independent spec/security review trước merge/push
- [x] Implementation đã qua independent spec/security review; convergence ghi rõ giới hạn validation còn lại
