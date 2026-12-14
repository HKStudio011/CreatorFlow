# Specification Quality Checklist: M5.4 — Full Workflow MCP Server

**Purpose**: Validate specification completeness and quality before technical planning
**Created**: 2026-12-11
**Feature**: [spec.md](../spec.md)

## Content Quality

- [x] Full workflow và lý do external agents được nêu rõ
- [x] Mandatory sections hoàn chỉnh, không còn placeholder
- [x] Business requirements và builder design decisions được tách mục rõ
- [x] Technical design được gộp vào Spec Kit spec theo AGENTS.md, không tạo design doc song song

## Requirement Completeness

- [x] Không còn `[NEEDS CLARIFICATION]` marker
- [x] Full scope, private network, project allowlist và external allow đều là user decisions
- [x] Tool/task/auth requirements testable và có acceptance tương ứng
- [x] Success criteria đo được bằng real clients/artifacts
- [x] Async lifecycle, cancellation, one active task và lease semantics rõ ràng
- [x] Edge cases cover token rotation, CIDR/host, project denial, overwrite, active conflict và secrets
- [x] Scope loại trừ A2A, public Internet, stdio, OAuth và arbitrary process/workflow arguments
- [x] Dependencies/constraints của SDK, Core và test hosting được nêu rõ

## Feature Readiness

- [x] Functional requirements có acceptance criteria rõ
- [x] User scenarios cover primary flows và failure paths
- [x] Real acceptance yêu cầu external client, agent/delegation/media/timeline/external MCP
- [x] No-MCP backward compatibility và existing test/build gates được giữ
- [x] Spec sẵn sàng cho independent builder check; chưa phải implementation approval

## Notes

- User đã chọn full workflow C, private network B có toggle, project allowlist B và external allow A.
- Builder calls được liệt kê tường minh để user rà cùng bản cuối sau builder check.
- Bằng chứng convergence tại code `5d737726`: full DEFAULT **856/856 PASS**, npm và Windows/Linux builds PASS, Stage D **15/15** với **9 denied calls zero outbound**, secret scan PASS; xem [final review](../../../docs/reviews/2026-12-11-m5-4-ocr-delegate-review.md).
- Residual **Important**: `McpServerHost.RotateCertificateAsync` nhả `_lifecycleSync` trước `StartAsync`, nên concurrent Stop/Dispose có thể bị theo sau bởi listener restart ngoài ý muốn. User đã chọn merge local với rủi ro được công bố; **T011 chưa hoàn thành** và real remote ComfyUI cancellation vẫn chưa được exercise.
- Checklist này chỉ đánh giá requirements quality; các ghi chú convergence bổ sung bằng chứng/rủi ro, không đánh dấu implementation hoặc T011 hoàn thành.
