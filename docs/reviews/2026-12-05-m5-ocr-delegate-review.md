# OCR Delegate Review — M5.1 Storyboard Delegation

**Ngày:** 2026-12-06  
**Source review:** `c655365..29c43e3`  
**Trạng thái:** **FINAL** — focused source review + independent whole-branch review + scoped fix re-review.  
**Chế độ:** guidance-only; không exploit probe, không mở rộng thành full security audit toàn repo.

## 1. Verification mới chạy

Các lệnh được chạy tuần tự, frontend trước tiên và các .NET build không chạy song song.

| Bước | Working directory / command | Kết quả |
|---|---|---|
| Frontend | `CreatorFlow.UI/vite-project`: `npm run build` | **PASS**, exit 0; TypeScript + Vite 8.1.5, 4 modules; emit `main.js` 78.96 kB và `styles.css` 11.95 kB; Vite 353 ms. |
| Full native xUnit | Repo root: `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj` | **PASS: 219/219**, failed 0, skipped 0; duration 4.217 s. Có analyzer warnings `xUnit1051`/`xUnit1031`, không có test failure. |
| Windows app | Repo root: `dotnet build CreatorFlow.App/CreatorFlow.App.csproj -f net10.0-windows10.0.19041.0` | **PASS**, 0 warnings / 0 errors; 16.90 s. |
| Linux head | Repo root: `dotnet build CreatorFlow.App.Linux/CreatorFlow.App.Linux.csproj` | **PASS**, 0 warnings / 0 errors; 2.89 s. |

`git diff --check master...HEAD`: **PASS**, không có output/whitespace error.

## 2. Real-model acceptance evidence đã có

Task 8 **không chạy lại model thật** và không gọi parent tool trực tiếp. Phần này chỉ đối chiếu artifact đã commit tại `48afca0`:

- `evidence/acceptance.log` ghi nhận parent dùng `AgentInstructions.Parent` và real `IChatClient` có function invoking; parent tự gọi `delegate_task`, tạo một delegation `storyboard` ở trạng thái `done`, một child session được liên kết và một draft hợp lệ.
- Child report được parse lại bằng `StoryboardParser`: đúng JSON schema, **3 shots**, không validation error. Canvas giữ nguyên signature trước Apply.
- Apply và persistence tạo **3 `Shot` nodes + 2 ordered chain edges**, `shotOrders=0,1,2`; draft chuyển `applied` và các evidence JSON parse thành công.
- `evidence/verification.json` có `result=passed`, `attempt=1`, toàn bộ checks `true`; kết thúc log là `ACCEPTANCE PASS` lúc `2026-12-05T15:16:57.7291881Z`.
- Log chỉ ghi `apiKeyConfigured=True`, không ghi giá trị API key. Model/server được ghi nhận là cấu hình local OpenAI-compatible của acceptance harness; không suy rộng thành kiểm chứng mọi provider.

## 3. Focused security review

### Nested calls và parent/child boundary

- `AgentDelegationService.DelegateAsync` từ chối ngay khi `parent.ParentSessionId != null` (`AgentDelegationService.cs:86-87`), trước khi tạo session/record hoặc gọi model. Test `DelegateAsync_ChildSessionCannotDelegateAgain` kiểm tra không có file mới.
- Child nhận một `AgentSession` mới có `ParentSessionId=parent.Id`; chỉ parent UI đăng ký `delegate_task`. Child tool list được tạo riêng và không chứa `DelegateTools`.
- Không thấy đường nested delegation hoặc child mutation qua tool registration trong diff.

### Budget, semaphore, timeout và audit

- Budget là 2 delegation cho `ParentMessageUtc` của user message mới nhất. `CountForMessageAsync` và check chạy trong per-parent `SemaphoreSlim`; lần thứ ba bị từ chối trước khi tạo child/record (`AgentDelegationService.cs:89-125`).
- Lock bao trọn count, save, child run và completion save; các service instance trong cùng process dùng static `ParentLocks`, nên hai child của cùng parent không chạy song song. Test concurrency dùng hai service instances xác nhận `maximumActive=1`.
- Linked timeout mặc định 120 giây; caller cancellation được rethrow, timeout được đổi thành `Timeout`, lỗi khác thành `Error`. `finally` lưu report/status/timestamps trước khi release lock.
- Test suite có case lần ba không tạo file, sequential execution, timeout, partial report khi lỗi và output over-limit.
- **Residual reliability note, không nâng thành security finding:** `ParentLocks` không remove semaphore theo parent id và không có cross-process locking. App hiện là single-process desktop và spec chỉ yêu cầu 1 active/parent; không có boundary violation mới được xác nhận.

### Read-only tools

- Child chỉ nhận đúng `get_canvas_summary`, `read_workspace_file`, `recall` (`AgentDelegationService.cs:201-211`).
- `CanvasTools.GetCanvasSummary` chỉ serialize dữ liệu; `WorkspaceTools.ReadWorkspaceFile` chỉ gọi `ReadTextAsync`; `MemoryTools.Recall` chỉ đọc `memory.json`.
- Không có `delegate_task`, `write_workspace_file`, `remember`, `create_text_node` hoặc `update_text_node` trong child options. Test assert chính xác tool-name set và canvas không đổi.

### Workspace containment

- `read_workspace_file` đi qua `WorkspaceFiles.Resolve`, tức `WorkspacePaths.ResolveWithinNoReparsePoints` (`WorkspaceFiles.cs:30-31,64-65`).
- Guard chặn rooted path, segment `..`, canonicalized escape và existing reparse point từ leaf tới root (`WorkspacePaths.cs:35-65,72-97`).
- Delegation/storyboard/session stores cũng dùng `IWorkspaceFiles`; không có absolute-path write hoặc file API trực tiếp trong implementation M5.1 mới.
- Không thấy containment bypass mới trong focused diff. Race thay đổi reparse point bởi local actor sau guard không được kiểm chứng và không được nâng thành finding khi actor đó đã có quyền filesystem tương đương.

### Output cap — **có finding Low M5-SEC-01**

- `DelegationRecord.Report` được cộng tối đa 20.000 UTF-16 characters; phần dư bị cắt, stream bị dừng và record chuyển `Error` với audit (`AgentDelegationService.cs:137-157,186-190`).
- Test `DelegateAsync_ReportOverLimit_IsTruncatedAndAuditedAsError` xác nhận report và persisted delegation đúng 20.000 ký tự.
- Tuy nhiên cap này không bao phủ toàn bộ bản assistant message được lưu trong child session; chi tiết ở mục 4.

### Apply/Cancel và rollback

- Apply chỉ nhận draft pending mới nhất, không validation error; `StoryboardApplyService` từ chối mọi status khác `Pending` trước mutation.
- UI snapshot node/edge lists trước Apply, lưu canvas rồi lưu draft. Nếu lưu canvas thất bại, memory lists được phục hồi. Nếu canvas đã lưu nhưng draft save thất bại, UI ghi lại canvas snapshot và phục hồi memory; nếu rollback cũng thất bại, UI đặt `storyboardRequiresReload` và chặn Apply tiếp (`AgentChat.razor:361-439`).
- `OnChanged` được gọi sau cả thành công lẫn rollback để diagram không giữ trạng thái stale. Cancel reload persisted draft và chỉ đổi `pending/invalid` thành `cancelled`.
- **Test gap:** chưa thấy durable UI fault-injection regression cho hai nhánh draft-save failure và rollback failure, đặc biệt invariant `storyboardRequiresReload`/refresh. Đây là khoảng trống kiểm thử, không phải lỗi rollback đã tái hiện.

### Secret handling và durable audit

- Diff M5.1 không thêm API key vào child instructions, delegation model hoặc storyboard model. `LlmClientFactory` giữ credential trong client và bỏ `Authorization` cho cấu hình keyless.
- `DelegationRecord.Task`, `Report`, `ErrorMessage` và child session messages được lưu plaintext trong workspace là yêu cầu audit của spec. Người dùng/model đưa secret vào prompt/report thì secret đó cũng có thể nằm trong audit; không có redaction. Đây là residual data-retention risk cùng trust domain, không phải cross-boundary disclosure mới.
- Evidence đã kiểm tra chỉ chứa flag `apiKeyConfigured` và nội dung storyboard giả định, không chứa credential. Không đọc hoặc in giá trị secret trong review này.

## 4. Finding

### M5-SEC-01 — Low: output cap không bao phủ child-session persistence

**Trạng thái:** **MINOR / accepted residual**; không phải Important và không chặn merge. Whole-branch review xác nhận parent-facing `DelegationRecord.Report` bị cap đúng 20.000 ký tự; child transcript chỉ là audit/log-size hardening, không phải bypass parent-facing output limit.

**Source trace:**

1. `AgentDelegationService.cs:141-150` chỉ cắt `StringBuilder report` của delegation trước khi break stream.
2. `AgentRuntime.cs:66-76` có `full` riêng và thực hiện `full.Append(text)` **trước** `yield return text` cho từng update.
3. Khi consumer break, `AgentRuntime.cs:79-87` chạy `finally` và lưu toàn bộ `full` làm assistant message của child session.
4. Vì vậy một update duy nhất dài 20.001 ký tự tạo `DelegationRecord.Report` đúng 20.000 ký tự nhưng `agents/<child>.json` vẫn chứa 20.001 ký tự. Nếu vượt cap ở một update lớn, phần vượt tối đa là phần còn lại của update đó; stream không tiếp tục vô hạn sau break.

**Boundary và hậu quả:** output từ child model là dữ liệu ít tin cậy và cap 20k là resource/audit control được spec nêu. Audit record được bảo vệ đúng, nhưng cùng output vẫn có thể vượt cap trong durable child session và transient `StringBuilder`. Hậu quả được giới hạn ở vượt ngưỡng tối đa một crossing update; không có code execution, mutation ngoài quyền hoặc workspace escape được suy ra.

**Đề xuất nhỏ nhất:** hoặc làm rõ spec rằng cap chỉ áp dụng cho `DelegationRecord.Report`, hoặc dùng một giới hạn chung cho report và child-session persistence. Thêm regression test từ chính case một chunk `20_001` ký tự, assert cả delegation report lẫn assistant message đã lưu đều tuân thủ giới hạn đã chọn. Không sửa production code trong Task 8 subagent này.

### Preview lifecycle — Important đã fix tại `29c43e3`

Whole-branch review phát hiện preview chỉ lọc `Pending/Invalid`, làm mất trạng thái `Cancelled` và có thể chọn lại draft Invalid cũ sau invalid→repair→Apply/Cancel.

- `StoryboardPreviewSelector` giờ chọn draft mới nhất theo `CreatedUtc` trước và độc lập với status; AgentChat dùng selector này và vẫn giữ `storyboardRequiresReload`.
- Apply chỉ hiển thị cho latest `Pending` không có validation error; handler tiếp tục kiểm tra persisted latest pending trước mutation.
- Regression `invalid→repair→Apply` và `invalid→repair→Cancel` chứng minh không reselect Invalid cũ. RED 5 case mới, focused GREEN **5/5**, full suite **224/224**; npm và Windows/Linux builds **0 warnings / 0 errors**.
- Scoped re-review: **ADDRESSED**, không có Critical/Important/Minor breakage mới.

## 5. Kết luận

- Verification ban đầu: **frontend PASS, 219/219 native xUnit PASS, Windows build PASS, Linux head build PASS**.
- Sau preview fix: **224/224 tests PASS**, npm và Windows/Linux builds đều **0 warnings / 0 errors**.
- Real-model acceptance artifact: **PASS**, parent tự delegate và Apply đúng 3 shots + 2 ordered edges; Task 8 không phát lại model.
- Không phát hiện Critical/Important mới về nested calls, budget/semaphore, read-only tools, workspace containment, rollback hoặc secret handling.
- Preview lifecycle Important đã được fix và scoped re-review **ADDRESSED**; M5-SEC-01 chỉ là Minor audit/log-size residual.
- **Không còn Important mở.** UI rollback fault-injection test gap được ghi nhận riêng, không phải lỗi đã tái hiện; không phải full security audit toàn repo.
