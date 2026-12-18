# Specification Quality Checklist: M6.1B Local Plugin System

## Content Quality

- [x] Phạm vi full file handlers + nodes + tools và user decisions enable-all/live lifecycle được ghi rõ
- [x] PluginSdk giữ net10-only và dependency direction một chiều
- [x] `PluginCatalog` là một nguồn trạng thái; snapshots/leases và unload semantics không mâu thuẫn
- [x] Plugin node persistence additive, missing-plugin behavior không làm mất dữ liệu
- [x] Agent/external-MCP adapters dùng cùng tool contract và giữ project permissions

## Requirement Completeness

- [x] Không còn `[NEEDS CLARIFICATION]`
- [x] Manifest/entry point/contribution validation và conflict rules có acceptance tương ứng
- [x] Enable-all không bị diễn giải thành sandbox hoặc bypass authentication/project policy
- [x] Live unload chặn operations mới, cooperative cancellation và `UnloadPending` được phân biệt
- [x] Sample plugin chứng minh handler + node + tool bằng real assembly/workspace/MCP evidence
- [x] Non-goals: marketplace, sandbox, Razor plugin UI, plugin management qua agent/MCP, forced unload

## Feature Readiness

- [x] Functional requirements có owning modules, integration seams và acceptance matrix
- [x] Full old+new tests/npm/sequential builds và independent Spec/Security reviews là exit gates
- [x] Builder check độc lập hoàn tất; không còn câu hỏi quan trọng trước planning
- [x] User approve design spec ngày 2026-12-17 trước khi viết implementation plan hoặc production code
