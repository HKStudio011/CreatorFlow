# OCR Delegate Review — M5.3 MCP Client

**Ngày review:** 2026-12-08  
**Branch / HEAD:** `fix/mcp-process-exit-race` / `d380bfdfc21a79ef8a1356629b7b9ca0a9a718cc`
**Phạm vi source:** F01 addendum `6f9d7e4..d380bfd`
**Trạng thái:** **FINAL CLEAN — F01 đã đóng; T009/SC-006 đạt; không còn Critical/Important mở.**

> Đây là bản draft do subagent Task 9 chuẩn bị. Theo chỉ đạo của controller, không dispatch OCR Delegate/reviewer, không chạy exploit probe, không đổi production/test code và không tạo audit directory. Security review ở guidance mode, dựa trên source và dependency contract đã pin.

## 1. Verification thực tế

Các lệnh build/test bắt buộc chạy **tuần tự** từ working tree tại HEAD `60f82f3`; `tasks.md` đã có sẵn thay đổi của controller và không bị subagent chỉnh sửa.

| Lệnh | Kết quả |
|---|---|
| `npm run build` trong `CreatorFlow.UI/vite-project` | **PASS** — TypeScript + Vite 8.1.5; 4 modules; `main.js` 78,96 kB (gzip 27,97), `styles.css` 11,95 kB (gzip 4,20); 433 ms; không báo warning/error. |
| `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj` | **PASS** — **462/462**, 0 failed, 0 skipped; duration 1m09s465ms. Có 68 analyzer warnings ở các test file cũ: 63 `xUnit1051`, 5 `xUnit1031`; 0 errors. |
| `dotnet build CreatorFlow.App/CreatorFlow.App.csproj -f net10.0-windows10.0.19041.0` | **PASS** — **0 warnings / 0 errors**, 6,63 s. |
| `dotnet build CreatorFlow.App.Linux/CreatorFlow.App.Linux.csproj` | **PASS** — **0 warnings / 0 errors**, 2,70 s. Đây là compile-check trên Windows, không phải Linux runtime acceptance. |
| `pwsh -NoProfile -File specs/010-m5-3-mcp-client/run-real-acceptance.ps1 -SelfTest` | **PASS** — cả PowerShell và C# harness canary; tổng `rawOnlyMissCount=200`; escape depth 5, case-insensitive; không dùng secret thật. |
| `git diff --check master...HEAD` | **PASS** — không có whitespace error. |
| Process query sau test/self-test | **PASS** — không còn `CreatorFlow.McpTestServer` hoặc acceptance harness process. |

Log tổng hợp và các lưu ý về các lần secret-scan ad-hoc nằm tại `.superpowers/sdd/plan/task-9-report.md`.

## 2. Dual-transport evidence và no-MCP compatibility

Evidence đang commit ở HEAD đã được tạo lại sau khi script nhận thay đổi secret-scan ở `60f82f3`; token/PID khác với evidence ở `fdcbebe`. Production source không đổi sau T008, vì vậy Task 9 không lặp lại real-model run mà kiểm tra evidence hiện tại và chạy thêm `-SelfTest`.

| Kiểm tra | stdio | Streamable HTTP |
|---|---:|---:|
| `status=PASS`, real-model invocation hoàn tất | Có | Có |
| Snapshot tool count | 1 (`mcp__acceptance__echo`) | 1 (`mcp__acceptance__echo`) |
| Audit total / `Done` / denied+error | **1 / 1 / 0** | **1 / 1 / 0** |
| Original protocol identity | `echo` | `echo` |
| Token trong session, response, audit args/result | Đúng cả 4 | Đúng cả 4 |
| Manager disposed | Có | Có |
| Process cleanup | Root + 1 child đã exit | HTTP server đã exit |
| Source-evidence và temp-log secret scan | PASS, 6 evidence files | PASS, 6 evidence files |

Kiểm tra bổ sung trong Task 9:

- Scan lại cả **12 committed evidence files** bằng configured/dummy secret variants, raw và JSON-escaped đến depth 5: **0 matches** (1.272 variants, không in secret).
- Scan toàn bộ committed M5.3 diff bằng configured secret variants: **0 matches** (18 variants, không in secret).
- `server.json` chỉ giữ `[REDACTED]` cho environment/header; không có credential trong evidence đã đọc.
- Không có MCP config thì gateway trả snapshot rỗng, `AgentTooling.MergeTools` giữ built-ins theo thứ tự cũ và manager không tự start process. Toàn bộ old+new suite **462/462** là backward-compatibility gate; child delegation vẫn chỉ có read-only built-ins.
- Core chỉ reference `ModelContextProtocol.Core 2.4.1`; ASP.NET hosting/test server chỉ nằm trong `CreatorFlow.McpTestServer` và test reference có `ReferenceOutputAssembly=false`.

## 3. Focused security review — các kiểm soát đúng

- **Direct stdio/no shell:** `DirectStdioClientTransport.cs:64-90` dùng `ProcessStartInfo.FileName`, `ArgumentList`, `UseShellExecute=false`; không `cmd.exe`/shell. Process ownership đi qua `Process` instance và `Kill(entireProcessTree: true)`, không quét/kill theo tên process.
- **Curated environment:** `SdkMcpClientSessionFactory.cs:100-118` bắt đầu từ SDK defaults, overlay config và đặt `InheritEnvironmentVariables=false`; `DirectStdioClientTransport.cs:83-88` gọi `Environment.Clear()` trước khi overlay. Contract/lifecycle tests kiểm tra parent-only secret không vào child.
- **HTTP không SSE downgrade:** `SdkMcpClientSessionFactory.cs:121-135` pin `HttpTransportMode.StreamableHttp`; SSE-only contract test bị reject, không fallback.
- **HTTPS rule:** `McpServerValidator.cs:106-131` chỉ nhận HTTP(S), plain HTTP chỉ exact `localhost`, `127.0.0.1`, `::1`; remote plain HTTP bị từ chối.
- **Policy/identity:** `McpConnectionManager.cs:186-205` yêu cầu manager chưa dispose, đúng current `ConnectionState`, server ON, connection identity không đổi và tool ON. Disable/delete/transport replacement vì thế chặn wrapper ngay cả khi snapshot cũ còn tồn tại. `McpToolGatewayTests.cs:147` chứng minh inner call count bằng 0 sau mid-run disable.
- **Skill/child scope:** Automation tách MCP ids khỏi built-ins, resolve intersection và fail trước model khi bất kỳ required id nào stale/denied (`AutomationManager.cs:467-536`). `AgentDelegationService` không nhận gateway; parent/child isolation test xác nhận child có 0 MCP tools.
- **Bounds:** connect/list có timeout và late-session cleanup; result budget 65.536 UTF-8 bytes được áp trước khi trả model; audit previews 4.000 chars; unsupported content báo lỗi tường minh. Lifecycle tests bao phủ timeout, disconnect, late connect và repeated dispose.
- **Redaction tại audit/UI discovery:** configured header/environment values và common secret keys được redact; escaped JSON và nested JSON có regression. `/mcp` dùng `SafeDisplay` cho health/error/tool/audit và password inputs cho secret fields.

Các kết luận tích cực trên không che hai khoảng hở dưới đây.

## 4. Findings

### M5.3-F01 — Important: process-exit backstop có thể thoát trước khi stdio tree được dọn

**Boundary / kết quả:** một stdio server do CreatorFlow sở hữu có thể tiếp tục chạy với quyền user và configured environment sau khi host đã thoát. Điều này vi phạm FR-009/acceptance “không còn process do app sở hữu sau shutdown”; test disposal bình thường không chứng minh được nhánh process-exit bị chặn.

**Source evidence:**

1. `McpShutdownCoordinator.cs:40-64` chờ tối đa 5 giây ở `ShutdownAtProcessExit`, nhưng `ShutdownCoreAsync` phải đợi Automation xong rồi mới bắt đầu dispose MCP.
2. `McpShutdownCoordinatorTests.cs:58-79` chứng minh trực tiếp khoảng hở: khi Automation bị chặn, backstop 50 ms trả về với `connectionDisposals=0`; MCP chỉ được dispose khi continuation được release sau đó. Trong process-exit thật, không còn host để chạy continuation đó.
3. Ngay cả khi đã tới MCP disposal, `SdkMcpClientSessionFactory.ShutdownTimeoutSeconds=10` và `SdkMcpClientSession.cs:30-44` có graceful window 10 giây, dài hơn backstop 5 giây.
4. `AgentChat.razor:397-398` tạo interactive snapshot bằng `CancellationToken.None`. `McpConnectionManager.cs:241-305,323-329` không có manager-shutdown token cho connect/list đang giữ per-server gate; `DisposeAllAsync` chờ gate bằng `CancellationToken.None`. Dispose có thể vì vậy vẫn xếp sau connect/list tới timeout cấu hình (tối đa 300 giây) thay vì cancel và kill ngay.
5. `DirectStdioClientTransport` sở hữu `Process` managed object nhưng không có OS job-object/kill-on-parent-exit backstop. Kill chỉ xảy ra khi cleanup code chạy được.

**Đề xuất nhỏ nhất:** thêm manager-owned shutdown cancellation vào mọi connect/list; khi bắt đầu shutdown phải invalidate invocation và signal/kill owned stdio trees trước khi chờ Automation/graceful completion. Giữ ordering graceful cho đường close bình thường nếu cần, nhưng process-exit path phải có hard-cleanup không phụ thuộc continuation sau 5 giây. Thêm regression có live root+child với Automation bị chặn và một non-cooperative interactive connect; khi backstop trả về phải assert các PID đã exit, không chỉ assert ordering task.

### M5.3-F02 — Important: raw MCP exception vượt qua redaction và có thể vào UI/run artifact

**Boundary / kết quả:** một HTTP server đã nhận configured Authorization/API-key header (hoặc stdio child nhận configured environment) có thể đưa giá trị đó vào protocol/transport error. Audit được redact, nhưng raw exception được rethrow; ở terminal error nó có thể được hiển thị và lưu nguyên giá trị vào project automation run. Như vậy secret chuyển từ settings boundary sang UI/artifact không cùng mức bảo vệ, trái yêu cầu UI/evidence/audit không lộ secret.

**Source evidence:**

1. `McpPolicyTool.cs:93-115` gán `audit.ErrorMessage=error.Message`, sau đó `throw;` nguyên exception; chỉ bản trong audit đi qua `RedactMessage`. `McpPolicyToolTests.cs:323-344` xác nhận audit sạch nhưng không assert/sanitize exception mà caller nhận.
2. `LlmClientFactory.cs:50-52` dùng `FunctionInvokingChatClient` mặc định. Dependency contract Microsoft.Extensions.AI 11.0.1 ghi `IncludeDetailedErrors=false` chỉ làm error gửi lại model thành generic; `MaximumConsecutiveErrorsPerRequest=3` và khi vượt giới hạn exception được rethrow cho caller. Cờ mặc định này không bảo vệ terminal UI/run error.
3. `AgentChat.razor:428` gán trực tiếp `error=ex.Message` và render tại line 72, không qua `McpRedactor`.
4. `AutomationManager.cs:558-563` lưu trực tiếp `active.Run.Error=error.Message`; `Automations.razor:289,487-489` render run error không redact. Đây là persisted project artifact, không chỉ exception trong bộ nhớ.

**Đề xuất nhỏ nhất:** tại `McpPolicyTool`, giữ audit/category/cancellation semantics nhưng ném ra sanitized, bounded exception thay vì raw remote message; không đẩy việc này xuống từng UI caller. Thêm regression ở cả wrapper và terminal host path với dummy secret: exception cuối, interactive error và persisted Automation error đều không chứa secret. Giữ timeout/cancellation phân biệt rõ để scheduler/lease không đổi semantics.

## 5. Deferred-minor triage

- **M5.3-M01 — failure logs của acceptance chỉ detect, chưa sanitize tại sink.** `run-real-acceptance.ps1:248-250,714-723,1013-1015` ghi raw build/server/harness output trước scan; scan ở `1038-1039` chạy sau đó và `finally` tại `1072-1076` chỉ xóa `runRoot` khi thành công. Nếu một failure output chứa secret, scan sẽ fail nhưng thư mục lỗi được giữ lại cùng raw log. Hiện không thấy secret thật trong source/evidence và fixture hiện tại không có đường in credential đã xác nhận, nên ghi nhận hardening/minor thay vì nâng thành vulnerability đã chứng minh. Nên redact tại sink hoặc trong `catch/finally` trước khi giữ failure artifacts, và chỉ đặt scan-pass flags từ kết quả scan thật.
- **M5.3-M02 — manager giữ raw, unbounded health error.** `McpConnectionManager.cs:545-549` trả `error.Message` trực tiếp. Các caller hiện tại đã có `SafeDisplay`/`RedactError`, nên chưa có disclosure được xác nhận trên đường này; nên chuyển redaction/cap về manager boundary để tránh caller tương lai quên kiểm soát.
- 68 analyzer warnings thuộc test files cũ, không phải app-build regression; có thể xử lý độc lập với M5.3.
- Linux mới compile-check trên Windows; không suy ra runtime GTK/WebKitGTK acceptance.

## 6. Kết luận cho controller

- Verification, dual-transport evidence, process query và secret scans hiện tại đều **PASS**.
- **F01 và F02 là 2 Important mở**: cần fix bằng regression tests và scoped re-review trước khi tuyên bố SC-006/no-Critical-Important.
- M01/M02 là deferred-minor triage, không dùng để che hai Important trên.
- Không commit, không chỉnh `tasks.md`, không thay đổi production/test source trong Task 9 này.

## 7. Final whole-branch + fix-wave re-review (2026-12-08)

- Whole-branch review xác nhận F01/F02 và bổ sung F03 external identity leaks; yêu cầu đóng null-entry và M01 trước merge.
- Fix wave tại `b2ed3aa` đạt **477/477 tests**, npm + Windows/Linux **0/0**, fresh stdio/http real-model acceptances PASS, PID cleanup và escaped/failure-log scans PASS.
- Scoped re-review xác nhận **F02, F03, null-entry và M01: ADDRESSED**.
- **F01: NOT ADDRESSED.** `DirectStdioClientTransport.ConnectAsync` check disposed/cancellation trước `Process.Start`, nhưng `_process` chỉ publish sau Start. `Abort()` có thể chạy giữa các bước này, thấy null và return; process sau đó start mà không còn abort hợp lệ. Process-exit path cũng không chờ gate/late cleanup, nên backstop có thể return trước khi root/child được dọn.
- Test hiện chờ PID file trước abort nên chưa ép được interleaving start/publish/abort. Cần synchronized publication/abort hoặc post-publication recheck cùng forced-interleaving regression.
- **Không có fix wave thứ hai theo SDD final-review cap. Merge vẫn bị chặn; SC-006 mở. User phải chọn hướng xử lý residual F01.**

## 8. F01 OS-enforced ownership — final convergence (2026-12-10)

Phần này thay thế trạng thái mở ở Section 7 bằng kết quả sau khi user chọn **A — OS-enforced process ownership** và Linux **fail-fast**.

### Implementation và evidence

- **Windows:** `IOwnedProcess` + C# P/Invoke `CreateProcessW`, `PROC_THREAD_ATTRIBUTE_JOB_LIST`, `PROC_THREAD_ATTRIBUTE_HANDLE_LIST`, `CREATE_SUSPENDED` và `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`. Job được gán trước initial thread; process/stdio publish trước `ResumeThread`; Job handle không inherited.
- **Native failure handling:** cleanup finally đóng streams/process/Job, giữ original exception và dùng kill-on-close fallback. `UpdateProcThreadAttribute.Attribute` width là deferred Minor, không phải confirmed runtime defect với constants hiện tại.
- **Real host-death:** retained OS handles chứng minh root/child/grandchild alive trước `TerminateProcess` và exit sau host death trước fixture cleanup. Compatible outer Job về `ActiveProcesses=0`; incompatible outer Job báo lỗi rõ, không unmanaged fallback.
- **Transport cleanup:** shared completion, worker-backed hard wait, bounded Abort, kill/wait/dispose failures không `Disposed`/untrack và primary connect exception được giữ bằng `ExceptionDispatchInfo`.
- **Linux:** direct `setsid` + `setpriv --pdeathsig`, dedicated spawning thread và actionable fail-fast khi thiếu prerequisites; post-timeout kill/wait/drain đều bounded. WSL **17/17**, gồm real parent-death với `PR_GET_PDEATHSIG=9`, host/root wait-status SIGKILL và setsid-only control sống.
- **Linux root-exits-first:** final cleanup luôn thử kill owned PGID kể cả root đã exit; ESRCH khi root đã exit được chấp nhận, lỗi khác fault cleanup. Regression RED trước fix cho thấy `Disposed` khi child còn sống, GREEN sau khi group được dọn.

### Verification cuối

- Focused F01 **100/100**; full DEFAULT **523/523 PASS**, 0 failed/skipped.
- npm PASS; Windows build **0 errors / 1 NU1903 warning**, Linux build **0 errors / 2 NU1903 warnings** cho `Microsoft.Extensions.Validation 10.0.15` hiện hữu. Không có dependency change trong wave.
- Fresh stdio/http: mỗi transport đúng một real-model `echo`, một `Done` audit, zero denied/failure; PID root/child/server đều exit.
- Independent recursive secret scan **25/25 files PASS**, escaped depth 5; không còn fixture process trên Windows/WSL.

### Review và residual limits

- Final whole-branch review: Windows release gate sạch; hai Linux findings được yêu cầu sửa.
- Final fix wave `d380bfd`: cả hai findings được scoped re-review **ADDRESSED**, không Critical/Important breakage mới.
- **T009/F01 và SC-006 đạt.** Không còn Critical/Important mở.
- Linux vẫn **best-effort**, không claim descendant parity: fork/credential/session escapes, parent-before-arm race và systemd/cgroup guarantee nằm ngoài phạm vi spec.
- Deferred non-blocking: `UIntPtr` signature polish, test-server `InternalsVisibleTo`, overlapping-launch test, handle-isolation oracle reliability và pre-existing Automation `File.Replace` flake.
