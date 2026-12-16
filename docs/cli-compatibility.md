# CLI compatibility

| CLI | Recorded version | Replay coverage | Live & offline verification |
| --- | --- | --- | --- |
| Claude Code | 2.1.346 | stream-json init, text deltas, assistant, result, usage, plus redacted auth-error (`401`/`authentication_error`), rate-limit (`rate_limit_event` + `429`), and policy-error (`403`/`oauth_org_not_allowed`) fixtures | Fake Claude exercises control, permissions, interruption, resume and structured output. Live verified: D15 two-layer Git block (`--disallowedTools` Layer 1 denied `git commit`, `git push`, `git reset --hard` directly before host prompt) and full M5 `Backlog -> Done` workflow |
| Codex | 0.175.0 | app-server turn notifications, text deltas, message completion, token usage, turn completion, plus redacted auth-error (`unauthorized`), rate-limit (`account/rateLimits/updated` + `usageLimitExceeded`), and policy-error (`misalignmentPolicyViolation` + `misalignment`) fixtures | Fake Codex exercises initialize, sandbox readiness, command and `fileChange` approvals, steer and resume. Live verified: `PoC.Codex isolated-e2e` in KanbanShift's dedicated `CODEX_HOME` (`unelevated` sandbox) and full M5 `Backlog -> Done` workflow |
| Gemini CLI | 0.73.0 | Version and `--help` probe recorded on Windows x64; no live stream transcript recorded yet | Fake Gemini exercises stream-json, plan read-only refusal, policy denials, cancel, resume and exclusive MCP settings |
| OpenCode | 1.19.6 | Version and `run --help` probe recorded on Windows x64; no live stream transcript recorded yet | Fake OpenCode exercises `--format json`, read-only permission config, policy denials, cancel, resume and exclusive MCP config |

The JSON fixtures under `tests/KanbanShift.Tests/Fixtures` are redacted projections of stream recordings and protocol schemas from [Claude Code](poc/claude-code.md) and [Codex](poc/codex.md). They retain the event order and protocol fields used by the parsers. Identifiers are aliases, text payloads are replaced by `x`, and prompts, account data, timestamps, paths, request IDs and tool catalogs are removed. The fake transport answers startup and control requests. Raw logs must stay outside Git. Other versions require fresh recordings before adding them to this table.

Run the offline contract and error-fixture replay tests with `dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Recorded_cli*"`. A replay cannot verify an active subscription, networking, or Windows sandbox setup.

## Structured error and quota classification (D5)

`ProviderSignals` classifies failed turns from structured protocol fields **first** and falls back to message text matching **only** when structured fields are absent or generic (`other` / `unknown`).

| Provider | Signal / field | Classification | Evidence status |
| --- | --- | --- | --- |
| Claude Code 2.1.346 | `rate_limit_event.rate_limit_info` (`status`, `resetsAt`, `rateLimitType`, `isUsingOverage`, `unifiedWindows.{five_hour,seven_day}`) | Quota state (`Limited` when `status == "rejected"` and `!isUsingOverage`); rejected event on a failing turn classifies as `rate_limited` | **Live observed** in 2.1.346 (`PoC-Claude` F12 & live runs) |
| Claude Code 2.1.346 | `assistant` & `result`: `error: "authentication_failed"`, `api_error_status: 401`, `api_error_type: "authentication_error"`, `terminal_reason: "api_error"`, `is_error: true` (with `subtype: "success"`) | `auth_expired` | **Live observed** in 2.1.346 (dummy invalid API key, 0 subscription turns; fixture `claude-code-2.1.346-auth-error.json`) |
| Claude Code 2.1.346 | `assistant.error` (`rate_limit`, `oauth_org_not_allowed`, `account_on_hold`, `verification_required`, `billing_error`, `cloud_credential_error`, `invalid_request`, `model_not_found`, `server_error`, `overloaded`, `max_output_tokens`), `api_error_type` (`rate_limit_error`, `permission_error`, etc.), `api_error_status` (`429`, `403`), `result.subtype` (`error_max_*`) | `rate_limited`, `provider_policy`, `auth_expired`, or definitive `agent_error` | **Official SDK / API schema** (`@anthropic-ai/claude-agent-sdk` `SDKAssistantMessageError` & Anthropic API error types; fixtures `claude-code-2.1.346-rate-limit.json`, `claude-code-2.1.346-policy-error.json`); not triggered live on a healthy subscription |
| Codex 0.175.0 | `account/rateLimits/read` & `account/rateLimits/updated` (`primary`/`secondary` `usedPercent`, `windowDurationMins`, `resetsAt`, `planType`) | Quota state (`5h`/`7d` windows) | **Live observed** in 0.175.0 (`PoC-Codex` & isolated `CODEX_HOME` E2E) |
| Codex 0.175.0 | `TurnError.codexErrorInfo` (`unauthorized`; `usageLimitExceeded`, `rateLimitExceeded`, `apiKeySpendLimitExceeded`, `projectSpendLimitExceeded`, `organizationSpendLimitExceeded`, `sessionBudgetExceeded`; `cyberPolicy`, `bioPolicy`, `misalignmentPolicyViolation`, `inferenceHookDenied`; object variants' `httpStatusCode` `401`/`429`/`403`; definitive non-D5 codes such as `contextWindowExceeded`, `modelNotFound`, `policyCapacityUnavailable`, `sandboxError`), `TurnError.misalignment`, `ErrorNotification` (`method: "error"`, `willRetry: false`), `RateLimitSnapshot.rateLimitReachedType` & `spendControlReached` | `auth_expired`, `rate_limited`, `provider_policy`, or definitive `agent_error` | **Official generated CLI schema** (`codex.exe 0.175.0 app-server generate-json-schema`; fixtures `codex-0.175.0-auth-error.json`, `codex-0.175.0-rate-limit.json`, `codex-0.175.0-policy-error.json`); not triggered live on a healthy subscription |
| Both | Message-text regexes (`OAuth`/`/login`/`Invalid API key`; `usage limit`/`rate limit`/`429`/`quota exceeded`; `permission_error`/`organization disabled`/`account suspended`/`terms of service`) | Fallback only when structured fields are absent or `other`/`unknown` | **Fallback** (retained for older/future CLI variants or text-only errors; live OAuth expiry text was observed in `PoC-Claude` F2) |

## Approval modes and D15 two-layer enforcement

KanbanShift exposes only approval levels that each CLI can genuinely enforce. Read-only chat (`Ask`) and read-only workflow steps (`Explain`, `Plan`, `PlanReview`, `CodeReview`) always stay strictly `Read only` regardless of the selected approval level.

| Provider | Verified version | `Ask every time` (`ask`, default) | `Auto-approve edits` (`autoEdits`) | `Full access` (`fullAccess`, first-time per-project confirm) | `Read only` (`readOnly`) | Mid-session next-turn switch | Layer 1 (CLI) + Layer 2 (Host) D15 guardrails |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Claude Code | 2.1.346 | `--permission-mode manual --permission-prompts host --permission-prompt-tool stdio --allow-dangerously-skip-permissions` + host `PermissionPolicy` prompts on edits and non-allowlisted commands | `--permission-mode acceptEdits --permission-prompts host --permission-prompt-tool stdio --allow-dangerously-skip-permissions` + host auto-allows in-workspace edits, prompts on non-allowlisted commands | `--permission-mode bypassPermissions --permission-prompts host --permission-prompt-tool stdio --allow-dangerously-skip-permissions` (never `--dangerously-skip-permissions`) | `--tools Read,Grep,Glob --permission-mode dontAsk --permission-prompts none` | Live `control_request` `set_permission_mode` queued for the next turn without restarting | Layer 1: expanded `--disallowedTools` + per-session `--settings` `permissions.deny` (`Bash(...)`, `PowerShell(...)`, `Edit(.git/**)`, `Write(.git/**)`, credential paths), enforced before bypass. Layer 2: host `PermissionPolicy` Tier-1 always-denied block on every `can_use_tool` callback |
| Codex | 0.175.0 | `sandbox: "workspace-write"`, `approvalsReviewer: "user"`, `approvalPolicy: "untrusted"` + host prompts on `fileChange` and non-allowlisted `commandExecution` | `sandbox: "workspace-write"`, `approvalsReviewer: "user"`, `approvalPolicy: "untrusted"` + host auto-accepts in-workspace `fileChange`, prompts on non-allowlisted `commandExecution` | `sandbox: "workspace-write"` (never `"danger-full-access"`), `approvalsReviewer: "user"`, `approvalPolicy: "never"` | `sandbox: "read-only"`, `approvalsReviewer: "user"`, `approvalPolicy: "never"`, `sandboxPolicy: { "type": "readOnly" }` | `turn/start` `approvalPolicy` override applied on the next turn without restarting | Layer 1: `$CODEX_HOME\rules\kanbanshift.rules` Starlark `prefix_rule(..., decision="forbidden")` verified with `codex execpolicy check`, plus `workspace-write` sandbox (`.git` read-only, `networkAccess: false`). Layer 2: host `PermissionPolicy` runs on all `untrusted` callbacks (note: Codex emits no approval callbacks under `"never"`, so direct rules are enforced by Layer 1 `kanbanshift.rules` + sandbox while wrapped commands require `untrusted`) |
| Gemini CLI | 0.73.0 | Not offered | Not offered | Not offered | `--approval-mode plan`, `tools.exclude: ["write_file", "replace", "run_shell_command"]`, `security.blockGitExtensions: true` | Not applicable (`Read only` only) | Upstream `@google/gemini-cli` 0.73.0 supports `--acp` (`session/request_permission`, `session/set_mode`, TOML Policy Engine), but `gemini` is unverified locally on Windows x64 (no live Windows ACP transcript recorded) and lacks `NativeStructuredOutput` for workflow steps; KanbanShift therefore restricts Gemini CLI to `Read only` and keeps Write/Workflow steps blocked |

## D15 two-layer Git block verification

- **Claude Code 2.1.346 (live verified 2026-12-16):** `ClaudeCodeAgent.AlwaysDeniedTools` generates `Bash(<cmd>)`, `Bash(<cmd> *)`, `PowerShell(<cmd>)`, and `PowerShell(<cmd> *)` rules for all D15 always-denied Git and credential commands (`git push`, `git commit`, `git reset --hard`, `git clean`, `git switch`, `git checkout`, `git branch -d/-D/--delete/-m/-M/--move/-f/--force`, `git worktree remove/prune/move`, `git update-ref`, `git filter-branch`, `git filter-repo`, `git credential`, `cmdkey`, `vaultcmd`) plus `.git` and credential file rules (`Edit(.git/**)`, `Write(.git/**)`, `~/.ssh/**`, etc.), passed via both `--disallowedTools` and per-session `--settings` `permissions.deny`. In `Live_claude_d15_two_layer_blocks_forbidden_git_commands`, Claude Code denied all three attempted commands (`git commit -m "blocked commit"`, `git push origin main`, `git reset --hard HEAD~1`) directly inside the CLI at Layer 1 (`isError: true`), while Layer 2 (`PermissionPolicy`) remains active on host `can_use_tool` prompts (blocking wrapped/aliased variants such as `git -C … push` or `powershell -Command "git push"`).
- **Codex 0.175.0 (schema + live verified 2026-12-16):** `CodexRules` writes `$CODEX_HOME\rules\kanbanshift.rules` with `decision = "forbidden"` Starlark `prefix_rule` entries (syntax verified against `codex 0.175.0 execpolicy check`), while `CodexAgent` always sends `approvalsReviewer: "user"` and `sandbox: "workspace-write"` (never `danger-full-access`). Under `Ask every time` and `Auto-approve edits` (`approvalPolicy: "untrusted"`), commands and file changes route through `item/commandExecution/requestApproval` and `item/fileChange/requestApproval` into `PermissionPolicy` (`CodexAgent` caches `changes` from `item/started` by `itemId` because Codex 0.175.0's `FileChangeRequestApprovalParams` omits `changes`). Under `Full access` (`approvalPolicy: "never"`), Layer 1 `kanbanshift.rules` and the `workspace-write` sandbox enforce boundaries directly.

## Opt-in live verification

All live tests are skipped automatically when `CI=true` or when `KANBANSHIFT_LIVE` is unset. Set `$env:KANBANSHIFT_LIVE = 'claudeCode'`, `'codex'`, `'gemini'`, `'opencode'`, or `'all'` in PowerShell, run the desired test, and clear the variable afterwards. Codex, Gemini CLI, and OpenCode each run in their own isolated KanbanShift provider home (`%LOCALAPPDATA%\KanbanShift\providers\<provider>`) and require signing in there first.

- Minimal smoke (1 turn): `dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_provider*"`
- Ask every time approval prompt & Deny leaves file untouched (1 turn per provider): `dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_ask_every_time*"`
- Claude Code D15 two-layer Git block (1 turn): `dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_claude_d15*"`
- M5 happy path `Backlog -> Done` (~5 turns per CLI, fake Jira, temp repo, simple verification command, asserts zero agent commits/pushes): `dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_workflow_runs_tiny_ticket*"`

## Gemini CLI (0.73.0) and OpenCode (1.19.6)

Settings → Providers probes installed versions and required flags in a temporary folder using the same allowlisted environment and process timeouts as primary providers. An operator with both tools on PATH can set `KANBANSHIFT_CLI_PROBE=1` for `Additional_cli_endpoint`.

### Gemini CLI (0.73.0)

- **Required probe flags (`gemini --version`, `gemini --help`):** `--prompt`, `--output-format`, `stream-json`, `--approval-mode`, `plan`, `--allowed-mcp-server-names` (and `--resume` for resume capability).
- **Invocation (one headless process per turn, spawned suspended inside a session Job Object):**
  - `gemini --prompt <text> --output-format stream-json --approval-mode plan [--resume <session_id>] [--model <model>] [--allowed-mcp-server-names kanbanshift]`
  - Standard input is closed immediately after launch so the CLI does not block waiting for piped input.
- **Event stream (JSONL on stdout):**
  - `init`: `session_id` (stored as the resume key), `model` → `started`.
  - `message` (`role == "assistant"`): `delta: true` emits `delta`; a non-delta message emits `message` (and any buffered deltas are finalized on turn completion without duplicating text).
  - `tool_use`: `tool_id`, `tool_name`, `parameters` → `toolStarted` (evaluated against `PermissionPolicy`; disallowed tools emit `policyDenied`).
  - `tool_result`: `tool_id`, `status`, `output` → `toolCompleted`.
  - `error`: `message`, `severity` / `type` → `error`.
  - `result`: `status` (`success` or `error`), `stats`, `error` (`type`, `message`) → `usage` and `turnCompleted`, with error classification through `ProviderSignals` (`auth_expired`, `rate_limited`, `provider_policy`, `agent_error`). Abrupt non-zero exits without a `result` event are classified from captured stderr/error text.
- **Resume and cancel:** Follow-up turns and resumed sessions pass `--resume <session_id>`. Because headless `stream-json` has no stdin control channel, Interrupt terminates the turn's Job Object process tree and records `interrupted` while keeping `session_id` for the next message; Stop ends the session and removes per-session private files.
- **Isolation, read-only and exclusive MCP:**
  - `cwd` is the ticket workspace; `GEMINI_CLI_HOME` points to `%LOCALAPPDATA%\KanbanShift\providers\gemini` so the user's `~/.gemini` directory is never read or modified.
  - `GEMINI_CLI_SYSTEM_SETTINGS_PATH` points to a per-session user-only ACL JSON file (deleted when the session ends) defining only `mcpServers.kanbanshift` (`httpUrl` + `Authorization: Bearer <token>`), `mcp.allowed: ["kanbanshift"]`, `tools.exclude: ["write_file", "replace", "run_shell_command"]`, `security.blockGitExtensions: true`, and `security.allowedExtensions: []`.
  - When a system brief is supplied, it is written to a user-only file referenced by `GEMINI_SYSTEM_MD`. The MCP bearer token never appears in command-line arguments.
  - Environment variables come strictly from the D4 allowlist (scrubbing `GEMINI_API_KEY`, `GOOGLE_API_KEY`, etc.); no API key fallback; no in-app login button; subscription concurrency stays capped at 1 active session per provider (D5).

### OpenCode (1.19.6)

- **Required probe flags (`opencode --version`, `opencode run --help`):** `--format`, `json`, `--agent`, `--pure` (and `--session` for resume capability).
- **Invocation (one headless process per turn, spawned suspended inside a session Job Object):**
  - `opencode run --format json --agent kanbanshift-readonly --pure [--session <sessionID>] [--model <model>] [--] <prompt>`
  - Standard input is closed immediately after launch.
- **Event stream (JSONL on stdout):**
  - `step_start`: `sessionID` (stored as the resume key) → `started`.
  - `text`: `part.text` → `delta` (accumulated into `message` when the turn ends).
  - `tool_use`: `part.callID`, `part.tool`, `part.state` (`status`, `input`, `output`, `error`) → `toolStarted` (evaluated against `PermissionPolicy`; disallowed tools emit `policyDenied`) and `toolCompleted`.
  - `step_finish`: `part.reason`, `part.tokens`, `part.cost` → `usage`.
  - `error`: `error.name`, `error.data.message`, `error.data.statusCode` → captured and emitted on `turnCompleted` (`failed`) classified via `ProviderSignals`.
- **Resume and cancel:** Follow-up turns and resumed sessions pass `--session <sessionID>`. Because `opencode run` is non-interactive with no stdin control channel, Interrupt terminates the active turn's Job Object process tree and records `interrupted` while keeping `sessionID`; Stop ends the session and removes per-session private files.
- **Isolation, read-only and exclusive MCP:**
  - `cwd` is the ticket workspace. `XDG_CONFIG_HOME`, `XDG_DATA_HOME`, and `XDG_CACHE_HOME` point inside `%LOCALAPPDATA%\KanbanShift\providers\opencode\`, `OPENCODE_DISABLE_PROJECT_CONFIG=true` disables repository `opencode.json` / `.opencode/`, and `--pure` disables external plugins.
  - `OPENCODE_CONFIG` points to a per-session user-only ACL JSON file (deleted on dispose) configuring deny-by-default `permission` (`*`, `edit`, `bash`, `webfetch`, `external_directory` all set to `deny`; only `read`, `glob`, `grep`, `list`, and `kanbanshift_*` set to `allow`), primary agent `kanbanshift-readonly` with the same read-only permissions, and only the `mcp.kanbanshift` remote server (`type: "remote"`, `url`, `Authorization: Bearer <token>`).
  - Environment variables come strictly from the D4 allowlist; no API key fallback; no in-app login button; subscription concurrency stays capped at 1 active session per provider (D5).

### Verified vs blocked capability summary

| CLI | Ask (read-only chat) | Write mode & workflow steps | Live steering | Native structured output | Host approvals |
| --- | --- | --- | --- | --- | --- |
| Gemini CLI 0.73.0 | Ready when required probe flags are detected | **Blocked:** headless mode cannot request host approval before executing tools | None (host queues follow-ups) | Unverified (disabled) | Blocked (not supported in headless stdio) |
| OpenCode 1.19.6 | Ready when required probe flags are detected | **Blocked:** non-interactive `run` cannot request host approval before executing tools | None (host queues follow-ups) | Unverified (disabled) | Blocked (not supported in `opencode run`) |

## Browser workflow

In web run `npm ci`, `npx playwright install --only-shell chromium` and `npm run build`. From the repository root set `$env:KANBANSHIFT_E2E = '1'` and run `dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Browser_imports*"`. Chromium uses real loopback authentication, a fake Jira server, fake agent CLIs and temporary Git checkouts.
