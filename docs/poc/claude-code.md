# PoC-Claude — Claude Code headless qua stdio

> Phase 0 · 2026-12-14 · Claude Code **2.1.345** (offline, bản đóng gói trong desktop app) và **2.1.346** (online, bản cài chính thức `%USERPROFILE%\.local\bin\claude.exe`) · model online: **sonnet** (`claude-sonnet-5-5`) · .NET SDK **11.0.101** · Windows 11 x64
> The PoC harness was removed after the decision was locked; see git history.
>
> **Trạng thái: HOÀN THÀNH.** Kết luận: **D4 (C# spawn CLI qua stdio JSON) khả thi**, mọi capability Phase 1 cần đều có. Có 4 điều chỉnh bắt buộc cho SPEC (mục "Cập nhật SPEC" cuối file).

## Phương pháp & kiểm chứng lại

Harness đã spawn `claude` với env dựng từ **allowlist**, gán vào **Windows Job Object** (`KILL_ON_JOB_CLOSE`), nói NDJSON qua stdin/stdout, ghi transcript có timestamp + redact. Chi phí quy đổi của toàn bộ lượt online (theo `total_cost_usd` do CLI báo, dùng subscription): ≈ **$0.27** (chưa tính 2 lượt thử auth precedence bằng shell).

Kiểm chứng lại trực tiếp trên Claude Code thật hiện dùng bộ test opt-in trong [`tests/KanbanShift.Tests/LiveProviderTest.cs`](../../tests/KanbanShift.Tests/LiveProviderTest.cs) với `$env:KANBANSHIFT_LIVE = 'claudeCode'` (chi tiết tại [`docs/cli-compatibility.md`](../cli-compatibility.md)):

```powershell
$env:KANBANSHIFT_LIVE = 'claudeCode'
dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_provider_answers_in_an_isolated_temporary_repository*"
dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_ask_every_time_prompts_and_deny_leaves_file_untouched*"
dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_claude_d15_two_layer_blocks_forbidden_git_commands*"
dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_workflow_runs_tiny_ticket_from_backlog_to_done*"
Remove-Item Env:KANBANSHIFT_LIVE
```

## Tóm tắt kết quả

| # | Kịch bản | Kết quả | Hệ quả thiết kế |
|---|---|---|---|
| 1 | `stream` | ✅ init 1.3s · delta đầu 2.5s · kết thúc 2.7s · RAM đỉnh **141 MB** · exit 0 khi đóng stdin | D17: 3 agent ≈ 0.5 GB là hợp lý |
| 2 | `steer` | ⚠️ Tin nhắn thứ 2 **xếp hàng tới hết turn** (2 result: dãy số rồi `STEERED`) — không chèn giữa turn | Live steering = *queue*; muốn đổi hướng ngay → interrupt + gửi lại (F9) |
| 3 | `interrupt` | ✅ `control_request interrupt` → result sau **53 ms** (`subtype: error_during_execution`, `is_error: true`); session dùng tiếp được | Cancel/Stop & steering khẩn cấp |
| 4 | `resume` | ✅ `--session-id <uuid>` → `--resume <uuid>` giữ ngữ cảnh (`KIWI-42`), cùng session id | D9: Resume sau Interrupted |
| 5 | `readonly-plan` | ⚠️ Workspace không đổi **nhưng** agent gọi `Write` và **ghi file plan vào `%USERPROFILE%\.claude\plans\…`**, tốn gấp ~8 lần | **Không dùng plan mode** cho Ask/Review (F10) |
| 6 | `readonly-tools` | ✅ `--tools Read,Grep,Glob --permission-mode dontAsk` → không có tool ghi, không side effect | Chuẩn read-only cho Ask/Review (D8, D11) |
| 7 | `schema` | ✅ `--json-schema` → `result.structured_output` đúng schema review D11 (`changes_requested`, finding `blocker`, AC-001 `not_met`); `result` cũng là chuỗi JSON | D11/D16/D22 dùng native structured output |
| 8 | `approval` | ✅ Cần **`--permission-prompt-tool stdio`** (cờ ẩn) + `--permission-prompts host` → `control_request can_use_tool`; **deny** → file không tạo, có `permission_denials`; **allow** → file tạo, `DONE` | D15 Approval Request khả thi |
| 9 | `initialize` | ✅ ~1s, không gọi model: models, capabilities, permission mode, version | Model selector + capability detection |
| 10 | `mcp-strict` | ✅ Chỉ server `kanbanshift` (dynamic), không MCP global | D14 khả thi |
| 11 | `job-kill` | ✅ Diệt cả cây process (cmd → ping) | D9 |
| 12 | auth precedence | ⚠️ `ANTHROPIC_API_KEY` **và** `ANTHROPIC_AUTH_TOKEN` trong env đều thắng OAuth | Env allowlist là bắt buộc (F3) |

## Phát hiện chi tiết

### F1 — Provider detection chỉ dùng CLI người dùng tự cài
Bản đóng gói trong Claude desktop app (`%APPDATA%\Claude\claude-code\<version>\<hash>\claude.exe`) đổi đường dẫn theo version và không phải bản người dùng quản lý. Detection: PATH → `%USERPROFILE%\.local\bin\claude.exe` → đường dẫn cấu hình tay.

### F2 — `auth status` không chứng minh gọi được
Với OAuth hết hạn, `auth status` vẫn `loggedIn: true`; lượt gọi thật trả `result` có **`subtype: "success"` nhưng `is_error: true`** ("OAuth session expired and could not be refreshed"). Sau khi đăng nhập lại: `authMethod: "claude.ai"`.
→ Auth status 3 mức (*Unknown / Reported / Verified*); nhận diện lỗi auth trong stream → `AuthExpired` + Re-login (lệnh chính thức `claude auth login`, D5). Parser luôn xét `is_error`.

### F3 — Biến env thắng OAuth, và không phải lúc nào cũng thấy được ⚠️
| Env inject | `auth status.authMethod` | `init.apiKeySource` | Kết quả |
|---|---|---|---|
| (không) | `claude.ai` | `none` | `pong` ✅ |
| `ANTHROPIC_API_KEY=<dummy>` | `oauth_token` (không phản ánh) | **`ANTHROPIC_API_KEY`** | `Invalid API key` |
| `ANTHROPIC_AUTH_TOKEN=<dummy>` | `oauth_token` | **`none`** (không phản ánh!) | `401 Invalid bearer token` |

→ Kiểm tra `apiKeySource` chỉ bắt được API key, **không** bắt được bearer token. **Chốt chặn duy nhất đáng tin là env allowlist** (F4). Kiểm tra `apiKeySource` giữ làm lớp phòng thủ thứ hai.

### F4 — Env cha chứa nhiều biến nhạy cảm
Đo trên máy này: 39 biến `ANTHROPIC_*`/`CLAUDE*` (gồm `ANTHROPIC_AUTH_TOKEN`, `ANTHROPIC_BASE_URL`, `CLAUDE_CODE_MESSAGING_TOKEN`, `CLAUDE_CODE_USER_EMAIL`, `CLAUDECODE`…).
→ `CleanEnvironment`: allowlist (`SYSTEMROOT, SystemDrive, WINDIR, COMSPEC, PATHEXT, PATH, USERPROFILE, HOMEDRIVE, HOMEPATH, APPDATA, LOCALAPPDATA, PROGRAMDATA, ProgramFiles*, TEMP, TMP, USERNAME, USERDOMAIN, COMPUTERNAME, NUMBER_OF_PROCESSORS, PROCESSOR_ARCHITECTURE, OS`) + inject tường minh. Áp dụng cho agent, verification commands, hooks.

### F5 — `initialize` cho capability & model không tốn quota
`{"type":"control_request","request_id":"…","request":{"subtype":"initialize"}}` → `control_response` ~1s: `models[]` (value, resolvedModel, displayName, supportedEffortLevels, supportsFastMode…), `commands`, `agents`, `current_permission_mode`, `sandbox_enabled`, `claude_code_version`, `capabilities[]`, `account.tokenSource`. `system/init` chỉ đến sau tin nhắn user đầu tiên.

### F6 — MCP Proxy injection + strict
`--mcp-config '{"mcpServers":{"kanbanshift":{"type":"http","url":"http://127.0.0.1:<port>/mcp/agent","headers":{"Authorization":"Bearer <session-token>"}}}}' --strict-mcp-config` → `mcp_status` chỉ có `kanbanshift`; header Authorization được CLI che.

### F7 — Job Object
Process con/cháu sinh sau khi gán job đều bị diệt bởi `TerminateJobObject`. Khe hở vài ms trước khi gán → app-level job từ lúc khởi động (PoC-Process chốt).

### F8 — Cờ mặc định đề xuất cho KanbanShift

```text
claude -p --input-format stream-json --output-format stream-json --verbose
       --include-partial-messages
       --session-id <uuid>            | --resume <uuid>
       --model <từ initialize>        [--effort <level>]
       --setting-sources ""           --settings <json KanbanShift sinh>
       --strict-mcp-config            --mcp-config <proxy json>
       --append-system-prompt <brief> (D24)
  Write steps (Explain/Plan/Implement):
       --permission-mode manual --permission-prompts host --permission-prompt-tool stdio
       --allowedTools <auto-allow D15> --disallowedTools <luôn-cấm D15>
  Read-only steps (Ask/Plan Review/Code Review):
       --tools Read,Grep,Glob --permission-mode dontAsk --permission-prompts none
  Structured output (Explain/Plan/Review):
       --json-schema <schema>
```
`--setting-sources ""`: `.claude/settings.json` của repo có thể chứa hooks/permissions = cấu hình không tin cậy (D25). `CLAUDE.md` của repo vẫn được CLI nạp (D24).

### F9 — Live steering = xếp hàng, không chèn giữa turn
Tin nhắn gửi khi đang chạy được giữ tới khi turn hiện tại kết thúc rồi mới xử lý (có `--replay-user-messages` để xác nhận đã nhận; `interrupt` response có trường `still_queued`).
→ Capability `LiveSteering = Queued`. UI composer khi agent đang chạy: **Send (queue)** mặc định, và **Stop & send** = interrupt (53 ms) rồi gửi. Không giả lập "chèn ngay".

### F10 — Plan mode không phải read-only thuần
Trong `--permission-mode plan`, agent gọi `Write` để ghi plan vào `%USERPROFILE%\.claude\plans\…` (ngoài workspace), gọi `ToolSearch`/`ExitPlanMode`, chi phí ~$0.10 so với ~$0.013 của biến thể chỉ có tool đọc.
→ Read-only = **giới hạn tool** (`--tools Read,Grep,Glob`) + `dontAsk` + `--permission-prompts none`. Fingerprint trước/sau (D11) vẫn là lưới an toàn.

### F11 — Approval routing
`can_use_tool` request có: `tool_name`, `display_name`, `input`, `description`, `permission_suggestions`, `blocked_path`, `tool_use_id`. Trả lời:
```json
{"type":"control_response","response":{"subtype":"success","request_id":"<id>",
  "response":{"behavior":"allow","updatedInput":{…}}}}
{"type":"control_response","response":{"subtype":"success","request_id":"<id>",
  "response":{"behavior":"deny","message":"<lý do>"}}}
```
Thiếu `--permission-prompt-tool stdio` thì `--permission-prompts host` **không** gửi request ra host (tự từ chối). Cờ này không có trong `--help` → rủi ro thay đổi; giữ trong contract tests.

### F12 — Quota subscription có trong stream
Event `rate_limit_event.rate_limit_info`: `status`, `rateLimitType`, `resetsAt`, `unifiedWindows.{five_hour, seven_day}.{utilization, resetsAt, status}`, `overageStatus`, `isUsingOverage`.
→ Đáp ứng yêu cầu "subscription quota tracking" (SPEC mục 3) mà không cần API riêng: status bar hiển thị % cửa sổ 5h/7 ngày + thời điểm reset; cảnh báo khi `isUsingOverage`.

### F13 — Kết quả & chi phí trong `result`
`result` chứa `num_turns`, `duration_ms`, `total_cost_usd`, `usage` (input/output/cache tokens), `permission_denials[]`, `structured_output` → đủ cho token usage tracking (D18 `UsageReported`) và hiển thị findings.

## Cập nhật SPEC đề xuất

1. **D4:** env agent = **allowlist** + inject tường minh (bắt buộc — `ANTHROPIC_AUTH_TOKEN` không lộ qua `apiKeySource`); kiểm `init.apiKeySource` khớp profile làm lớp thứ hai. Capability `LiveSteering` của Claude Code = `Queued`.
2. **D5:** auth 3 mức; nhận diện lỗi auth trong stream → Re-login; detection chỉ dùng CLI người dùng cài.
3. **D8/D11:** read-only = `--tools Read,Grep,Glob --permission-mode dontAsk --permission-prompts none` (không dùng plan mode).
4. **D15:** approval = `--permission-prompts host --permission-prompt-tool stdio` + control protocol `can_use_tool`.
5. **Bổ sung:** quota subscription từ `rate_limit_event`; models/capabilities từ `initialize`; chạy với `--setting-sources ""`.
