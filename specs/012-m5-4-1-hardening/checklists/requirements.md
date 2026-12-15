# Specification Quality Checklist: M5.4.1 Hardening

## Content Quality

- [x] Remote cancellation ownership và real-img2img outcomes rõ ràng
- [x] Queue-aware pending/running/absent semantics testable
- [x] Remote timeout, local cleanup và secret constraints đầy đủ
- [x] Không tạo design doc song song ngoài Spec Kit spec

## Requirement Completeness

- [x] Không còn `[NEEDS CLARIFICATION]`
- [x] Pending delete, running interrupt, absent no-POST và post-cancel verification có acceptance
- [x] Cancel trước return, trong poll và after-runner-return được bao phủ
- [x] Remote failure vẫn local cleanup và sanitized status
- [x] Real remote queue và img2img evidence bắt buộc; video thiếu model ghi `needs-validation-models`
- [x] Non-goals: no A2A/plugin/model install/custom workflow/shell/public Internet

## Feature Readiness

- [x] Functional requirements có exact interfaces và owning tasks
- [x] Full old+new tests/npm/sequential builds là exit gates
- [x] Independent spec/security review trước merge/push
- [x] Spec sẵn sàng cho implementation review; chưa phải implementation approval

## Convergence Evidence

- [x] Spec review approve targeted `prompt_id`; security gate có 0 findings sau real A/B stale-ID proof, B tiếp tục và hoàn tất với output thật
- [x] Full DEFAULT 873/873 PASS; npm và sequential Windows/Linux builds đều 0 errors
- [x] Real pending/running cancellation và img2img có sanitized evidence; async queue confirmation và targeted TOCTOU regression được giữ làm acceptance evidence
- [x] Giới hạn còn lại được nêu tường minh: text2video/img2video là `needs-validation-models` do thiếu WAN/CLIP Vision; không claim implementation ComfyUI nào khác đã được kiểm chứng
- [x] Cooperative 10s remote deadline giữ token sống tới khi provider hoàn tất theo contract; outer `WaitAsync` dư thừa đã bị loại bỏ sau merged-test race, regression lặp lại 5/5 và full DEFAULT 873/873 PASS
