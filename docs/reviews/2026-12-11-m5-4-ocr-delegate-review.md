# M5.4 — OCR Delegate final review và convergence

- **Branch:** `011-m5-4-mcp-server`
- **Code được review cuối:** `6f900c8c0dbbfeea7d5db524274557f66e16cfb2` (`6f900c8`)
- **Phạm vi:** whole-branch review đến `4568d61`, scoped re-review `4568d61..5d73772` cho final fix wave và independent lifecycle re-review tại `6f900c8`.
- **Bằng chứng chính:** `.superpowers/sdd/plan/progress.md`, `final-fix-report.md`, `final-fix-brief.md` và `specs/011-m5-4-mcp-server/evidence/`.
- **Quyết định convergence:** certificate lifecycle fix được independent re-review **Approved**, không phát hiện breakage mới; cả chín final-fix findings trước đó vẫn **ADDRESSED**. **T011 ĐÃ HOÀN THÀNH** sau khi npm và Windows/Linux builds PASS. Real remote ComfyUI cancellation vẫn là giới hạn validation, **not exercised / not claimed**.

## 1. Verification tại final code

Các kết quả test/review được ghi nhận từ final verification của code `6f900c8`; npm và Windows/Linux builds dưới đây được chạy lại trong bước viết tài liệu convergence.

| Gate | Kết quả |
|---|---|
| Full DEFAULT `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj` | **857/857 PASS**, 0 failed, 0 skipped |
| Các focused suites của chín nhóm final fix và deterministic lifecycle regression | PASS sau behavioral RED tương ứng |
| `npm run build` | PASS; frontend emit `styles.css` và `main.js` |
| Windows `CreatorFlow.App`, `net10.0-windows10.0.19041.0` | PASS, 0 warnings, 0 errors |
| Linux head `CreatorFlow.App.Linux` | PASS tuần tự sau Windows, 0 warnings, 0 errors |
| Real external acceptance Stage D | **15/15 PASS**, gồm **9 denied calls với zero outbound** |
| `git diff --check` | PASS |

## 2. Ba trục review

| Trục | Phát hiện và xử lý | Kết luận convergence |
|---|---|---|
| **Standards** | Review whole-branch không có hard violation; các baseline smells chỉ là judgement calls. Việc T005 giữ payload/CTS của terminal task được nâng thành merge-blocking resource-lifetime defect và đã sửa bằng cleanup có điều phối, durable terminal cancel và fail-closed persistence. | Không còn finding Standards nào trong chín nhóm final fix; lifecycle race ở mục 6 cũng đã được đóng và independent re-review **Approved**. |
| **Spec** | Các gap về certificate generate/rotate, rebind/fingerprint, `ClientIp` trong Recent calls, copy/placement và deterministic tool contract đã được sửa. Metadata acceptance cũng được làm rõ để không giả trạng thái commit/preservation. | Những gap này đã được re-review **ADDRESSED**; lifecycle Important đã đóng nên FR-013/SC-006 được đóng trong phạm vi review/test. Real remote ComfyUI cancellation vẫn **not exercised / not claimed**. |
| **Security** | Security diff gate ban đầu có 5 findings, gồm 2 high: generic control-plane writes, metadata-only read-only trust, denied audit mở project trái phép, external reads không giới hạn và `uniqueItems` có chi phí bậc hai. Final fix bổ sung authorization/resource bounds và Stage D kiểm chứng các deny gates. | Cả năm finding và các fix liên quan đã **ADDRESSED**; secret scan sạch. Lifecycle race đã được sửa và independent re-review không phát hiện breakage mới. |

## 3. Chín nhóm final fix đã re-review

Cả **9/9** finding dưới đây được scoped re-review đánh giá **ADDRESSED**.

| # | Nhóm | Kết quả đã kiểm chứng |
|---:|---|---|
| 1 | Deterministic tool contract | Thêm server-owned `run_shell` vào `ExpectedTools` đúng thứ tự; bốn deterministic failures `wait`/`run_shell` trên stdio/http đã GREEN mà không nới assertion. |
| 2 | Terminal external-task resource lifetime | Terminal completion loại opaque payload và dispose CTS có điều phối, chỉ giữ ownership metadata tối thiểu; terminal `CancelAsync` vẫn idempotent qua durable record; lỗi terminal-save giữ fail-closed state. |
| 3 | Control-plane writes | Direct `write_workspace_file` và external-agent `WorkspaceTools` dùng shared canonical guard cho protected control records và path variants; root `canvas.json` vẫn chỉ đi qua validated/notified mutation; interactive path không đổi. |
| 4 | Trusted read-only authorization | Thêm `TrustedReadOnlyTools` mặc định rỗng, legacy-null-safe, clone/validate và recheck khi snapshot/live invocation. Read-only không còn được suy ra từ name/description/`ReadOnlyHint`; process execution vẫn bị chặn tuyệt đối. |
| 5 | Denied-call audit project boundary | Call chưa có authorized `WorkspaceFiles` chỉ audit ở workspace root, không mở denied project; project tồn tại/không tồn tại nhận cùng sanitized denial và không tạo project-existence oracle. |
| 6 | Bounded external reads | External direct/agent reads giới hạn **65,536 bytes**, đọc tối đa max+1 và reject trước result/audit-preview allocation; UTF-8/BOM và no-escape/no-reparse được giữ; interactive reads không đổi. |
| 7 | Array uniqueness CPU/cancellation | External schema arrays bị chặn trên **256 items** trước uniqueness/outbound; cancellation chạy xuyên schema matching/uniqueness; arbitrary-precision JSON-number semantics được giữ. |
| 8 | Certificate và management page | Thêm confirmed certificate generate/rotate, private-listener rebind, fingerprint/health usable và current-user-only ACL; Recent calls có redacted `ClientIp`; secrets không xuất hiện trong notices; copy/switch đúng spec. |
| 9 | Acceptance metadata/convergence | Dùng `acceptanceCommitPendingAtGeneration`, refresh `gitHead`, bỏ legacy flag và derive preservation statuses từ các stage hiện có thay vì hard-code `true`. |

## 4. Real external-client acceptance matrix

Các PASS dưới đây chỉ áp dụng cho phạm vi thực sự đã chạy và evidence đã lưu.

| Stage / kịch bản | Bằng chứng thực tế | Trạng thái |
|---|---|---|
| **A — Network/auth/private HTTPS** | **7/7 checks**; official MCP discovery 18 tools; selected RFC1918 NIC thật `192.168.1.12:8443`; missing/wrong token, wrong CIDR/Host và plain HTTP đều bị deny. | **PASS** |
| **B — Project, agent, delegation** | Rerun sau agent-schema fix giữ **7/7** project/read-write checks; real model tạo đúng một durable text node và link `SessionId`; project khác không bị thay đổi; storyboard delegation ở `pending`, chưa apply; một child chỉ có read-only built-ins. | **PASS** |
| **C — ComfyUI media và timeline/MP4** | Real `text2img` hoàn thành 25/25, PNG 1024×1024 và link `MediaTaskId`; export từ generated asset là H.264 1920×1080, 24 fps, 30 frames/1.25s, AAC pad/trim và encoded order đúng. | **PASS** |
| **D — External MCP policy** | **15/15 checks**, **9 denials có outbound delta = 0**; trusted-read-only OFF, project/read gates, destructive/process/shell gates, annotation preservation, timeout và redaction đều được kiểm chứng trên real server/outbound boundary. | **PASS** |
| **Remote ComfyUI cancellation** | Không có real remote cancellation run hoặc evidence tương ứng. | **NOT EXERCISED — không được claim PASS** |

Ma trận tổng hợp nằm tại `specs/011-m5-4-mcp-server/evidence/verification.json`; file này cũng ghi `remoteComfyUiCancellationExercised=false` và `remoteComfyUiCancellation=not-exercised`.

## 5. Secret scan

`specs/011-m5-4-mcp-server/evidence/secret-scan.json` báo **PASS, 0 findings** trên script, report và sanitized evidence. Phạm vi scan gồm:

- So khớp chính xác temporary bearer token, TLS password, LLM key, ComfyUI URL và configured external header/environment secrets.
- Private-key markers và common provider-token patterns.
- Cả text artifacts lẫn media artifacts trong evidence set.

Kết luận đúng là **không phát hiện secret trong phạm vi scan**, không phải bảo chứng tuyệt đối ngoài các artifact/pattern đã kiểm tra.

## 6. Certificate lifecycle race — đã đóng

Finding **Important** trước đây là `McpServerHost.RotateCertificateAsync` nhả `_lifecycleSync` **trước** rebind, cho phép concurrent Stop/Dispose hoàn tất rồi listener vẫn restart ngoài ý muốn. Tại commit `6f900c8c0dbbfeea7d5db524274557f66e16cfb2` (`6f900c8`), method giữ `_lifecycleSync` xuyên certificate rotation và `StartCoreAsync`; concurrent `StopAsync`/Dispose phải chờ rebind rồi mới dừng listener.

- Deterministic regression `RotateCertificateAsync_ConcurrentStop_DoesNotRestartListener` dùng rebind barrier để xếp lịch race, sau đó assert trạng thái `Stopped`, observed endpoint `null` và port đã đóng. Full DEFAULT ghi nhận **857/857 PASS**.
- Independent re-review đánh giá fix **Approved**, không phát hiện breakage mới; cả chín final-fix findings trước đó vẫn **ADDRESSED**.
- **T011 đã hoàn thành** sau khi full verification/review convergence và các build npm, Windows, Linux đều PASS; FR-013/SC-006 không còn bị chặn bởi Important này.
- Real remote ComfyUI cancellation vẫn **not exercised / not claimed**; đây là giới hạn validation độc lập, không phải lifecycle race còn mở.
