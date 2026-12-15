# PoC-Codex — `codex app-server` qua stdio (JSON-RPC)

> Phase 0 · 2026-12-14 · Codex CLI **0.175.0** (gọi thẳng `codex.exe` native trong gói npm `@openai/codex-win32-x64`) · model online **`gpt-6.2-sol`**, effort `low` · tài khoản ChatGPT · .NET SDK 11.0.101 · Windows 11 x64
> Harness: [`tools/poc/PoC.Codex`](../../tools/poc/PoC.Codex) (dùng chung JobObject/CleanEnvironment/Redactor với PoC-Claude) · Kết quả: [`codex/results.json`](codex/results.json) · Transcript đã redact: [`codex/transcripts/`](codex/transcripts)
>
> **Trạng thái: HOÀN THÀNH (có 1 việc phụ chờ người dùng — xem cuối file).** Kết luận: **D4 khả thi với Codex**, giao thức còn giàu hơn Claude Code (steering thật). Nhưng **bắt buộc chạy Codex trong `CODEX_HOME` riêng của KanbanShift** — home mặc định của người dùng làm rò cấu hình, hooks, skills, MCP và (trên máy này) làm hỏng sandbox.

## Cách chạy lại

```powershell
cd tools/poc/PoC.Codex
$codex = "<path>\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\codex.exe"
dotnet run -c Release -- offline      --codex $codex --out ../../../docs/poc/codex
dotnet run -c Release -- sandbox-exec --codex $codex --out ../../../docs/poc/codex
dotnet run -c Release -- online       --codex $codex --model gpt-6.2-sol --effort low --out ../../../docs/poc/codex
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

## Việc phụ chờ người dùng

Chạy lại `stream/schema/approval-allow` trong `CODEX_HOME` riêng (sandbox `unelevated`) để xác nhận end-to-end: cần đăng nhập Codex cho home đó bằng lệnh chính thức. Không chặn Phase 1.
