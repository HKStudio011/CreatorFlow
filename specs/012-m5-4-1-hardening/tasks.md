# M5.4.1 Hardening Tasks

- [x] T001 Add queue-aware `ComfyUiClient.CancelPromptAsync` and pending/running/absent/verification/ownership regressions.
- [x] T002 Integrate `IMediaProviderCancellation` with ExternalMediaService before local cleanup, bounded remote timeout and sanitized `remoteCancellation` status.
- [x] T003 Add and run `-Stage Hardening` for real remote cancel + real img2img; record video modes `needs-validation-models` and sanitized evidence.
- [x] T004 Run full DEFAULT/npm/sequential Windows+Linux builds, independent spec/security review and convergence docs.

Dependencies: T001 → T002 → T003 → T004. No parallel implementation. T003 chỉ PASS remote cancel khi prompt thật biến mất khỏi `/queue`; model unavailable không được chuyển thành PASS.
