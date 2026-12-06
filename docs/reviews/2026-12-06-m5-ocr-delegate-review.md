# OCR Delegate Review — M5.2 Declarative Skills & In-app Automation

**Ngày:** 2026-12-07  
**Branch / HEAD:** `009-m5-2-skills-automation` / `e2b3fec`  
**Phạm vi source:** `c44400f..e2b3fec`  
**Trạng thái:** **FINAL — whole-branch review + scoped fix re-review đều PASS.**

> Đây là bản draft do subagent chuẩn bị. Theo chỉ đạo của controller, **không dispatch OCR Delegate/reviewer** và không thực hiện exploit probe. Security review ở guidance mode, chỉ đọc source; không đổi production code hoặc test.

## 1. Verification thực tế

Các lệnh .NET chạy tuần tự, không build song song.

| Lệnh | Kết quả |
|---|---|
| `npm run build` (trong `CreatorFlow.UI/vite-project`) | **PASS** — TypeScript + Vite 8.1.5; 4 modules; `main.js` 78.96 kB, `styles.css` 11.95 kB; 598 ms. |
| `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj` | **PASS sau fix** — 295/295 tests, 0 failed, 0 skipped. Trước fix: 284/286 với 2 failures. |
| `dotnet build CreatorFlow.App/CreatorFlow.App.csproj -f net10.0-windows10.0.19041.0` | **PASS** — 0 warning, 0 error; 12.57 s. |
| `dotnet build CreatorFlow.App.Linux/CreatorFlow.App.Linux.csproj` | **PASS** — 0 warning, 0 error; 2.19 s. |
| Focused `OnceDue_StartIsIdempotent_RunsOnceThenDisables` | **PASS** khi chạy riêng — 1/1; 1.791 s. |
| Focused `ScheduledRunsAcrossProjects_GlobalLockPreventsParallelModelCalls` | **PASS sau fix** — trước fix expected `Done`, actual `Error` do Windows read/replace race. |
| `git diff --check c44400f..HEAD` | **PASS** — không có whitespace error. |

### Test failures đã được chẩn đoán và đóng

- Cross-project failure: Windows read/replace race khi run-history readers mở file bằng sharing cũ trong lúc writer thay destination bằng `File.Move`. Fix reader dùng `FileShare.ReadWrite | FileShare.Delete` + bounded retry, overwrite destination trên Windows dùng `File.Replace`; regression nhiều reader/writer đồng thời pass.
- One-shot full-suite-only failure: helper trước chỉ chờ `Done` nên che mất terminal state khác. Helper mới chấp nhận mọi terminal state và assertion/timeout kèm `Status`, `Error` và serialized run artifact. Không tăng timeout để che lỗi; full suite sau fix **295/295 PASS**.

## 2. Real scheduled acceptance đã commit

Tóm tắt từ evidence tại commit `0140d17` (acceptance chạy trên base `8c1f9ae`), **không phải lần chạy lại trong Task 8**:

- `verification.json`: `status=passed`, `credentialsIncluded=false`.
- Manager start `12:21:27.1281401Z`; due `12:21:35.0855074Z`; start thật `12:21:35.1763911Z`; done `12:21:41.9732036Z`.
- 73 mẫu trước hạn không có run; sau khi hoàn tất quan sát thêm 3.2 giây vẫn **đúng một run**.
- Run `scheduled/done`, one-shot bị disable và `nextRunUtc=null`.
- `agent-session.json` có đúng một user message và một assistant message; session liên kết đúng run/owner.
- `canvas.json` có **đúng một text node** yêu cầu và không có edge.
- Skill chỉ cho `create_text_node`, nên `excludedTools=[]`; evidence này không trực tiếp chứng minh trường hợp skill khai báo `delegate_task`.
- Không thấy API key/secret trong các evidence JSON/log đã kiểm tra; chỉ có cờ `apiKeyConfigured=true`.

## 3. Findings

### M5.2-F01 — Important đã fix: cap 20 ký tự không giới hạn output trong lúc streaming

**Boundary / kết quả:** model OpenAI-compatible hoặc nội dung workspace khiến model sinh stream rất dài có thể làm bộ nhớ/CPU của app unattended tăng không bị chặn. Giới hạn 20.000 ký tự chỉ bảo vệ kích thước `AutomationRun` khi persist, không bảo vệ tiến trình lúc chạy.

**Source evidence:**

- `CreatorFlow.Core/Automations/AutomationManager.cs:345-365` tích lũy toàn bộ stream vào `StringBuilder`, gọi `output.ToString()` cho mỗi chunk, rồi chỉ save/cap sau khi stream kết thúc. Việc copy toàn chuỗi mỗi chunk còn tạo chi phí tích lũy.
- `CreatorFlow.Core/Agents/AgentRuntime.cs:66-87` đồng thời giữ một bản full output và persist toàn bộ assistant message vào child session.
- `CreatorFlow.Core/Automations/AutomationRunStore.cs:21-28,70-74` mới áp cap 20.000 ký tự tại `SaveAsync`.

Vì vậy, kể cả khi `automationRuns/<id>.json` cuối cùng bị cắt đúng cap, output trước đó vẫn không bounded và bản đầy đủ vẫn có thể nằm trong `agents/<session>.json`.

**Đề xuất nhỏ nhất:** đặt budget output trên chính đường automation/runtime (và/hoặc giới hạn token của request nếu provider hỗ trợ), append chỉ phần còn trong budget, tránh `ToString()` mỗi chunk. Quyết định rõ chính sách cap/retention cho child session; store cap một mình không đủ.

**Fix và evidence:** `BoundedAutomationOutput` chỉ giữ prefix tối đa 20.000 ký tự và streaming chỉ `Append`; `ToString()` chỉ còn trong `finally`. Regression stream 24.000 ký tự xác nhận run giữ đúng 20.000 ký tự đầu. Child-session full output được giữ theo spec, không phải live run buffer.

### M5.2-F02 — Important đã fix: race read-modify-write có thể ghi đè thao tác disable

**Boundary / kết quả:** thao tác tường minh `Enabled=false` của user có thể bị scheduled interval run ghi đè thành `true`, dẫn tới các model call/workspace mutation tiếp theo mà user đã yêu cầu dừng.

**Source evidence:**

- `CreatorFlow.Core/Automations/AutomationManager.cs:293-305` load definition, kiểm tra `Enabled`, rồi save lại sau `ApplyStartedSchedule` mà không có per-definition lock/CAS.
- `CreatorFlow.Core/Automations/AutomationManager.cs:387-399` giữ nguyên `Enabled` cho interval.
- `CreatorFlow.UI/Components/Pages/Automations.razor:446-464` độc lập copy một definition đã có trong UI, đổi `Enabled`, rồi save toàn bộ object.
- `CreatorFlow.Core/Automations/AutomationStore.cs:44-48` ghi đè toàn bộ JSON, không version check.

Interleaving khả dĩ: scheduled run load `Enabled=true` và vượt check → user save `Enabled=false` → run save snapshot cũ của interval với `Enabled=true`. Cùng cơ chế cũng có thể làm stale UI copy ghi đè `LastRunUtc`/`NextRunUtc` mới.

**Đề xuất nhỏ nhất:** tuần tự hóa mutation của cùng automation giữa manager và UI, hoặc dùng version/CAS; khi cập nhật schedule phải merge trạng thái enable/disable mới nhất thay vì overwrite snapshot cũ.

**Fix và evidence:** `AutomationStore` có per-workspace/automation lock; `UpdateAsync` load latest → mutate → save trong cùng lock. Manager mutate definition mới nhất thay vì save snapshot; UI enable/disable cũng reload latest trước khi sửa. Regression disable sau manager mutation, delete không resurrect và stale UI mutation giữ `LastRunUtc`/`NextRunUtc` đều pass.

### M5.2-F03 — Important đã fix: một lỗi project/store có thể dừng scheduler toàn app

**Boundary / kết quả:** một automation JSON malformed, project bị xóa giữa scan hoặc lỗi I/O tại một project có thể làm toàn bộ scheduled work của mọi project ngừng cho tới khi process/manager được tạo lại.

**Source evidence:**

- `CreatorFlow.Core/Automations/AutomationManager.cs:195-200` không có exception boundary quanh `startup`, timer loop hoặc `TickAsync`.
- `CreatorFlow.Core/Automations/AutomationManager.cs:156-183` enumerate/load/save tuần tự nhưng không cô lập lỗi theo project; một exception thoát khỏi tick.
- `CreatorFlow.Core/Automations/AutomationManager.cs:222-259` startup reconciliation cũng không cô lập lỗi; startup fault khiến scheduler không bước vào timer loop.

**Đề xuất nhỏ nhất:** giữ scheduler alive sau tick lỗi, cô lập failure theo project/definition, ghi health/error có giới hạn và tiếp tục project hợp lệ. Không nuốt lặp vô hạn một lỗi gây spam cần backoff/log cap.

**Fix và evidence:** exception được cô lập theo list-projects, từng project/definition và toàn tick; shutdown cancellation vẫn rethrow. Startup cô lập lỗi theo project/interrupted run/definition. Regression malformed project được repair và chạy ở tick sau, malformed definition không chặn sibling, health trace và disposal đều pass.

### Manifest folder id và Run now scope — đã fix

- `SkillLibrary` yêu cầu `skill.Id == directory` theo `Ordinal`, error nêu cả manifest id và directory id; cả `LoadAsync` và `ListAsync` có regression.
- `AutomationManager.RunNowAsync(projectName, definition)` mở đúng project được chọn; UI truyền `_selectedProject`. Regression hai project dùng cùng automation id chỉ tạo run/request ở project beta.
- **Run now project scope** từ whole-branch review cũng được đóng, không còn chọn nhầm definition của project khác.

## 4. Nhận định theo focus area khác

- **Global lock / lease:** chưa thấy đường song song model call trong cùng process qua source đã review. Interactive `AgentChat.razor:360-411` giữ lease suốt streaming và release trong `finally`; `AutomationManager.cs:473-477` release idempotent bằng `Interlocked.Exchange`; active run cũng release trong `finally`. Đây không phải lock liên process; nhiều app instance cùng workspace nằm ngoài đảm bảo hiện tại.
- **Read/write scope:** `AgentTooling.cs:44-65` chỉ instantiate tool trong allowlist; manager loại `delegate_task` và truyền `delegateTools=null` (`AutomationManager.cs:312-342`). `WorkspaceTools` nhận `active.Files` của đúng project; `WorkspaceFiles.cs:30-31` và `WorkspacePaths.cs:68-97` chặn escape/reparse point. Chưa xác nhận path escape hoặc tool ngoài allowlist.
- **Missed/shutdown reconciliation:** source có `interruptedIds` để tránh thêm missed run trùng, mark queued/running thành skipped, disable once và đưa interval về tương lai (`AutomationManager.cs:222-259,405-445`). Kết luận end-to-end vẫn bị chặn bởi full suite đỏ và scheduler liveness finding ở trên.
- **Secret handling:** evidence không chứa credential. Tuy nhiên task/output/assistant message là audit plaintext trong project và `error.Message` không có redaction (`AutomationManager.cs:372-377`); cap không phải secret redaction. Chưa có source evidence cho thấy API key thật bị ghi vào diff/evidence, nên không nâng thành vulnerability. Không đưa secret thật vào regression fixture/report.

## 5. Kết luận

- **Full native suite sau fix: 295/295 PASS**, npm build và Windows/Linux builds đều **0 warnings / 0 errors**.
- Real scheduled acceptance: 73 pre-due samples 0 run, sau đó đúng một scheduled run và một text node; automation disabled, session/canvas/run artifacts nhất quán.
- F01–F03, Windows persistence race, manifest folder-id và Run now project scope đều **ADDRESSED** bằng regression tests.
- Scoped re-review: **All findings addressed, no new Critical/Important breakage**.
- Residual process-local locks/health log cap và full child-session retention là các giới hạn đã ghi nhận, không phải Important mở. Linux mới chỉ compile-check trên Windows.
- **Không còn Important mở; SC-001 và SC-005 được đáp ứng trong phạm vi focused review này.**
