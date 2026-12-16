# PoC-Codex — `codex app-server` qua stdio (JSON-RPC)

> Phase 0 · 2026-12-14 · Codex CLI **0.175.0** (gọi thẳng `codex.exe` native trong gói npm `@openai/codex-win32-x64`) · model online **`gpt-6.2-sol`**, effort `low` · tài khoản ChatGPT · .NET SDK 11.0.101 · Windows 11 x64
> The PoC harness was removed after the decision was locked; see git history.
>
> **Trạng thái: HOÀN THÀNH (đã xác nhận end-to-end trong `CODEX_HOME` riêng ngày 2026-12-16).** Kết luận: **D4 khả thi với Codex**, giao thức còn giàu hơn Claude Code (steering thật). Nhưng **bắt buộc chạy Codex trong `CODEX_HOME` riêng của KanbanShift** — home mặc định của người dùng làm rò cấu hình, hooks, skills, MCP và (trên máy này) làm hỏng sandbox.

## Kiểm chứng lại với Codex thật

Live re-verification cho Codex chạy qua bộ test opt-in trong [`tests/KanbanShift.Tests/LiveProviderTest.cs`](../../tests/KanbanShift.Tests/LiveProviderTest.cs) (tự động skip khi `CI=true` hoặc khi chưa đặt `KANBANSHIFT_LIVE`; yêu cầu đã đăng nhập trước vào `%LOCALAPPDATA%\KanbanShift\providers\codex`; xem thêm [`docs/cli-compatibility.md`](../cli-compatibility.md)):

```powershell
$env:KANBANSHIFT_LIVE = 'codex'
# 1 lượt Ask read-only trong repo Git tạm
dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_provider_answers_in_an_isolated_temporary_repository*"
# Kiểm chứng Ask every time + Deny giữ nguyên file
dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_ask_every_time_prompts_and_deny_leaves_file_untouched*"
# Luồng M5 Backlog -> Done đầy đủ trong worktree tạm (kiểm tra sandboxStatus = ready, 0 commit/push)
dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_workflow_runs_tiny_ticket_from_backlog_to_done*"
Remove-Item Env:KANBANSHIFT_LIVE
```

Schema giao thức sinh từ chính CLI (nguồn sự thật cho adapter và contract tests): `codex app-server generate-json-schema --out <dir>` (~4.7 MB, 110 client requests, 10 server requests, ~90 notifications).

## Tóm tắt kết quả

| # | Kịch bản | Kết quả | Hệ quả thiết kế |
|---|---|---|---|
| 1 | `initialize` | ✅ 0.56s; `account/read` (type `chatgpt`, planType), `model/list` (8 model, effort levels, `isDefault`), `account/rateLimits/read` (`usedPercent`, `windowDurationMins`, `resetsAt`), `windowsSandbox/readiness` — **không gọi model** | Model selector, capability, quota |
| 2 | `env-auth` | ✅ `OPENAI_API_KEY`/`CODEX_API_KEY` giả trong env **không** đổi account (vẫn `chatgpt`) | An toàn hơn Claude Code; vẫn dùng env allowlist |
| 3 | `stream` | ✅ delta đầu 4.8s, xong 5.3s, RAM đỉnh **200 MB**; ⚠️ **28k input tokens** cho prompt 1 dòng ở home mặc định (AGENTS.md + skills + tool schema của 7 MCP server người dùng) | Cách ly home giảm context/chi phí |
| 4 | `steer` | ✅ **`turn/steer` chèn giữa turn**: cùng `turnId`, kết quả cuối `STEERED`, không có turn thứ hai | `LiveSteering = Inject` |
| 5 | `interrupt` | ✅ `turn/interrupt` → `turn/completed` status `interrupted` sau **119 ms**; thread dùng tiếp | Stop |
| 6 | `resume` | ✅ process mới + `thread/resume` giữ ngữ cảnh (`KIWI-42`) | D9 Resume |
| 7 | `readonly` | ✅ `sandbox: read-only` + `approvalPolicy: never` → không tạo file | Ask/Review |
| 8 | `schema` | ✅ `outputSchema` trong `turn/start` → tin nhắn cuối là JSON đúng schema D11; ⚠️ nội dung review "unclear" vì sandbox home mặc định hỏng (F5) | D11 dùng `outputSchema` |
| 9 | `approval` / `approval-allow` | ✅ server request `item/commandExecution/requestApproval` (`command`, `cwd`, `commandActions`, `proposedExecpolicyAmendment`, `availableDecisions`); `decline` → không chạy; `accept` → chuyển cho sandbox thực thi (bị lỗi sandbox F5 ở home mặc định) | D15 |
| 10 | `isolation` | ⚠️ override `config` của `thread/start` **gộp** với config người dùng, không thay thế (F3) | `CODEX_HOME` riêng |
| 11 | `isolation-home` | ✅ `CODEX_HOME` riêng + `config.toml` do KanbanShift sinh → chỉ MCP `kanbanshift`, `instructionSources: []`, không notify; nhưng **chưa đăng nhập** | Login riêng 1 lần (F6) |
| 12 | `sandbox-exec` | ⚠️ home mặc định: sandbox lỗi mọi lệnh; home riêng không cấu hình: **sandbox không thực thi, không báo lỗi**; home riêng + `[windows] sandbox="unelevated"`: ✅ đọc OK, ghi read-only bị chặn, ghi workspace-write OK | F5, F7 |

## Phát hiện chi tiết

### F1 — Gọi thẳng `codex.exe` native, không cần Node
Gói npm `@openai/codex` chứa `codex.exe` trong `node_modules/@openai/codex-win32-x64/vendor/x86_64-pc-windows-msvc/bin/` (kèm `codex-command-runner.exe`, `codex-code-mode-host.exe`). Detection: resolve `codex.cmd` trên PATH → lấy binary native bên cạnh; hoặc đường dẫn cấu hình tay. Không phụ thuộc Node khi chạy.

### F2 — Giao thức app-server (JSON-RPC, NDJSON, không cần trường `jsonrpc`)
- Bắt tay: request `initialize {clientInfo}` → notification `initialized`.
- Luồng chính: `thread/start {cwd, model, sandbox, approvalPolicy, config, developerInstructions}` → `turn/start {threadId, input:[{type:"text",text}], effort, outputSchema}` → notifications `turn/started`, `item/started`, `item/agentMessage/delta`, `item/completed`, `thread/tokenUsage/updated`, `account/rateLimits/updated`, `turn/completed {turn:{id,status,error,durationMs}}`.
- Điều khiển: `turn/steer {threadId, expectedTurnId, input}`, `turn/interrupt {threadId, turnId}`, `thread/resume {threadId, …}`.
- Server → client requests: `item/commandExecution/requestApproval`, `item/fileChange/requestApproval`, `item/permissions/requestApproval`, `item/tool/requestUserInput`, `mcpServer/elicitation/request` (+ legacy `execCommandApproval`, `applyPatchApproval`). Trả lời `{"decision":"accept"|"acceptForSession"|"decline"|…}`.
- Lỗi turn có mã máy đọc được: `turn.error.codexErrorInfo` (vd `modelNotFound`).
- `app-server` đang gắn nhãn **`[experimental]`** → rủi ro thay đổi; giữ contract tests + schema theo phiên bản.

### F3 — Config người dùng rò vào session ⚠️
Ở home mặc định (`~/.codex`), dù override `config` trong `thread/start`:
- **7 MCP server** của người dùng vẫn khởi động; override chỉ **thêm** `kanbanshift`. Tắt được server khai báo trong `config.toml` bằng `{"enabled": false}`, nhưng server do plugin/app cung cấp (vd `cua_repl`) làm `thread/start` lỗi `invalid transport`.
- `~/.codex/AGENTS.md` nằm trong `instructionSources`; agent đọc **skills global** của người dùng (`ponytail`, `gstack-review`) và gọi MCP `codegraph`, `node_repl` trong lúc review.
- **Hooks** của người dùng chạy (`hook/started` ×3 mỗi turn).
- `notify` (chạy chương trình sau mỗi turn) còn trong config hiệu lực; chỉ tắt được bằng `-c notify=[]` cấp process.
- Model mặc định trong config người dùng (`gpt-6.3-astra`) **không hợp lệ** với tài khoản ChatGPT → mọi turn lỗi `modelNotFound`.

### F4 — Kích thước context
Prompt 1 dòng ở home mặc định tốn **~28k input tokens** (instructions + skills + tool schemas). Home riêng loại bỏ phần này → rẻ hơn và quyết định được (deterministic) hơn.

### F5 — Windows sandbox ở home mặc định hỏng trên máy này
Mọi lệnh trong sandbox lỗi: `helper_sandbox_lock_failed: lock sandbox bin dir %USERPROFILE%\.codex\.sandbox-bin failed: SetNamedSecurityInfoW … 5` (Access denied), dù `windowsSandbox/readiness = ready` (mode `elevated`). Khả năng do xung đột với Codex desktop app dùng chung `~/.codex`. Hệ quả: review không đọc được file → AC `unclear`; lệnh đã `accept` vẫn không chạy.

### F6 — `CODEX_HOME` riêng của KanbanShift = cách ly sạch ✅
`CODEX_HOME=%LOCALAPPDATA%\KanbanShift\providers\codex` + `config.toml` do KanbanShift sinh:
```toml
notify = []
[windows]
sandbox = "unelevated"
[mcp_servers.kanbanshift]
url = "http://127.0.0.1:<port>/mcp/agent"
http_headers = { Authorization = "Bearer <session-token>" }   # sinh theo session, hoặc override qua thread config
```
→ chỉ MCP proxy, không AGENTS.md/skills/hooks/notify của người dùng. **Đăng nhập:** người dùng chạy lệnh chính thức với home này (`$env:CODEX_HOME=…; codex login`) — đúng D5 (không copy `auth.json`). Đổi lại: đăng nhập riêng 1 lần cho KanbanShift.

### F7 — Sandbox có thể "fail-open" im lặng ⚠️
Home riêng **chưa** khai báo `[windows] sandbox` → `readiness = notConfigured` và lệnh chạy **không sandbox, không lỗi** (ghi file thành công trong `readOnly`). `windowsSandbox/setupStart {mode:"unelevated"}` báo `success` nhưng không đổi gì cho tới khi config có `[windows] sandbox = "unelevated"`. Sau đó: đọc OK, ghi `readOnly` → `Access is denied`, ghi `workspaceWrite` OK; **không cần quyền admin**.
→ Trước mỗi session Codex, KanbanShift **bắt buộc** kiểm `windowsSandbox/readiness == ready`; khác → `ReadOnlyMode = false` → Ask/Review/Write steps **Blocked(ProviderSandboxNotReady)** với hướng dẫn. Lỗi `helper_sandbox_*` trong output lệnh → Blocked, không coi là lỗi code.

### F8 — Approval
`item/commandExecution/requestApproval` params: `kind, threadId, turnId, itemId, startedAtMs, environmentId, command, cwd, commandActions, proposedExecpolicyAmendment, availableDecisions`. Sau khi trả lời có notification `serverRequest/resolved`. Map sang D15: Allow once = `accept`, Allow for ticket ≈ `acceptForSession` (chỉ trong thread), Allow for project = KanbanShift tự nhớ rule + `accept`, Deny = `decline`.

### F9 — Usage & quota
`thread/tokenUsage/updated` (`total`/`last`: input, cached, output, reasoning tokens, `modelContextWindow`), `account/rateLimits/updated` + `account/rateLimits/read` (`usedPercent`, `windowDurationMins`, `resetsAt`) → đáp ứng token usage + subscription quota tracking.

## So sánh nhanh với Claude Code

| | Claude Code 2.1.346 | Codex 0.175.0 |
|---|---|---|
| Live steering | `Queued` | **`Inject`** (`turn/steer`) |
| Interrupt | ~50 ms | ~120 ms |
| Read-only | giới hạn tool | sandbox OS (cần `CODEX_HOME` riêng + `unelevated`) |
| Structured output | `--json-schema` → `structured_output` | `outputSchema` → tin nhắn cuối là JSON |
| Approval | control protocol (cờ ẩn) | server request có schema |
| Cách ly config | `--setting-sources ""`, `--strict-mcp-config` | **chỉ được bằng `CODEX_HOME` riêng** |
| Env API key thắng login | Có (⚠️) | Không |
| Model/capability | `initialize` | `model/list`, `account/read` |
| Quota | `rate_limit_event` | `account/rateLimits/*` |
| RAM đỉnh | ~141 MB | ~200 MB |

## Cập nhật SPEC đề xuất

1. **D4:** Codex chạy `codex.exe app-server` native; `LiveSteering = Inject`; luôn truyền `model` tường minh lấy từ `model/list`; contract tests dựa trên schema sinh bởi `generate-json-schema` của từng phiên bản.
2. **D5:** Codex dùng **`CODEX_HOME` riêng của KanbanShift**; đăng nhập = lệnh chính thức `codex login` với home đó (một lần); KanbanShift sinh `config.toml` của home này.
3. **D8/D11:** read-only của Codex = `sandbox: read-only` **chỉ khi** `windowsSandbox/readiness == ready`; nếu không → Blocked. Structured output qua `outputSchema`.
4. **D14:** MCP proxy của Codex khai báo trong `config.toml` của home riêng (không có "strict mode" ở home mặc định).
5. **D15:** approval qua `item/*/requestApproval`; ánh xạ quyết định như F8.

## Xác nhận end-to-end trong `CODEX_HOME` riêng (2026-12-16)

Kết quả lịch sử khi chạy kịch bản `isolated-e2e` với Codex CLI **0.175.0**, model `gpt-6.2-sol` (`effort: low`), trong `CODEX_HOME` riêng của KanbanShift (`%LOCALAPPDATA%\KanbanShift\providers\codex`, đã đăng nhập bằng lệnh chính thức `codex login`, `config.toml` có `notify = []` và `[windows] sandbox = "unelevated"`). Không lưu transcript thô vào Git. Để chạy lại live verification hiện tại, dùng `KANBANSHIFT_LIVE=codex` với `Live_provider_answers_in_an_isolated_temporary_repository` và `Live_workflow_runs_tiny_ticket_from_backlog_to_done` trong [`tests/KanbanShift.Tests/LiveProviderTest.cs`](../../tests/KanbanShift.Tests/LiveProviderTest.cs).

| # | Kịch bản | Kết quả trong `CODEX_HOME` riêng | So với home mặc định (F3–F5) |
|---|---|---|---|
| 1 | `initialize` | ✅ 626 ms · `account/read` (`chatgpt`), 9 model, `account/rateLimits/read` OK, `windowsSandbox/readiness = ready` | Sạch, không lỗi sandbox |
| 2 | `stream` | ✅ delta đầu 4.38 s · xong 3.81 s · RAM đỉnh **106 MB** · 21.3k input tokens · **0** user hook (`hook/started = 0`) | Giảm RAM (106 vs 200 MB), giảm ~7k input tokens, không rò hook/MCP cá nhân |
| 3 | `interrupt` | ✅ `turn/interrupt` → `interrupted` sau **58 ms** · lượt kế tiếp trả `AFTER` (`usable_after: true`) | Nhanh hơn (58 vs 119 ms) |
| 4 | `readonly` | ✅ `sandbox: read-only` + `approvalPolicy: never` → `files_created: []`, `workspace_unchanged: true` | Sandbox OS chặn ghi |
| 5 | `schema` | ✅ `outputSchema` → JSON hợp lệ, `verdict: "changes_requested"`, finding `major` tại `AuthService.cs:6`, `AC-001: not_met` | **Khắc phục hoàn toàn F5** (trước đây sandbox lỗi khiến `AC-001 = unclear`) |
| 6 | `approval` (decline) | ✅ `item/commandExecution/requestApproval` → `decline` → `file_created: false` | Khớp D15 |
| 7 | `approval-allow` (accept) | ✅ `item/commandExecution/requestApproval` → `accept` → `file_created: true`, trả `DONE` | **Khắc phục hoàn toàn F5** (trước đây sandbox lỗi `helper_sandbox_lock_failed`) |

### Phát hiện bổ sung từ kiểm chứng workflow live (Backlog → Done)

1. **`outputSchema` chặt của OpenAI Responses API:** khi `additionalProperties: false`, API từ chối (HTTP 400 `invalid_json_schema`) nếu bất kỳ khóa nào trong `properties` không có mặt trong `required`. Đã sửa `StepContracts.cs` để đưa `learnings` vào `required` và đổi `file`/`line` của `ReviewSchema.findings` thành nullable có mặt trong `required`, kèm unit test khóa chặt mọi schema step.
2. **`item/fileChange/requestApproval` không chứa `changes`:** theo schema `FileChangeRequestApprovalParams` sinh từ Codex 0.175.0, request chỉ mang `itemId` còn danh sách file nằm trong thông báo `item/started` (`type: "fileChange"`) liền trước. Đã cập nhật `CodexAgent.cs` lưu `changes` theo `itemId` để `PermissionPolicy` tự động duyệt ghi trong workspace và từ chối ghi ngoài workspace/vào `.git`.
