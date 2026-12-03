# Run Notes — M2 AI Agent (evidence, không screenshot)

**Ngày:** 2026-12-03 | **Branch:** `005-m2-ai-agent`

## Kiểm chứng tự động

| Việc | Kết quả |
|---|---|
| `dotnet test --project CreatorFlow.Test/CreatorFlow.Test.csproj` | **65/65 pass** (57 cũ + 6 agent tools/session + 2 runtime) — `test-results.txt` |
| `dotnet build CreatorFlow.App -f net10.0-windows10.0.19041.0` | 0 error / 0 warning |
| `dotnet build CreatorFlow.App.Linux` | 0 error / 0 warning |

## Acceptance với LLM thật (không screenshot)

- **Server:** aggregator `http://127.0.0.1:8317/v1` (OpenAI-compatible, có apiKey).
- **Model:** `nvidia/nemotron-3-nano-omni-30b-a3b-reasoning:free` (tools: true). Hai model Unsloth local không inference được (model_not_found) → dùng model cloud có tools.
- **Harness:** console tạm (`AgentSmoke`) dùng đúng `LlmClientFactory` + `AgentRuntime` + `CanvasTools` + `FunctionInvokingChatClient` của repo.

| SC | Kết quả |
|---|---|
| SC-001 unit test | 65/65 pass |
| SC-002 chat thật + log | Nhận response streaming; `chat-log.md` lưu prompt + response |
| SC-003 agent tạo node | Model gọi `create_text_node` → node Text `'cảnh 1: buổi sáng'` trong `canvas.json` (id `1afe0c4a…`) |
| SC-004 mở lại project | Session file `agents/<id>.json` chứa messages user+assistant; `canvas.json` chứa node |

## Ghi chú kỹ thuật

- `IChatClient` từ `Microsoft.Extensions.AI.OpenAI` + `FunctionInvokingChatClient` (tool loop tự động).
- `AgentRuntime` test bằng **fake IChatClient** (2 case: streaming chunks + error giữa stream).
- `ChatResponseUpdate.Text` read-only → fake dùng ctor `new ChatResponseUpdate(ChatRole.Assistant, chunk)`.
- webFetch/webSearch: mặc định TẮT (offline), chưa implement ở M2.
