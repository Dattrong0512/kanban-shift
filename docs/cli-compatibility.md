# CLI compatibility

| CLI | Recorded version | Replay coverage | Live & offline verification |
| --- | --- | --- | --- |
| Claude Code | 2.1.346 | stream-json init, text deltas, assistant, result, usage, plus redacted auth-error (`401`/`authentication_error`), rate-limit (`rate_limit_event` + `429`), and policy-error (`403`/`oauth_org_not_allowed`) fixtures | Fake Claude exercises control, permissions, interruption, resume and structured output. Live verified: D15 two-layer Git block (`--disallowedTools` Layer 1 denied `git commit`, `git push`, `git reset --hard` directly before host prompt) and full M5 `Backlog -> Done` workflow |
| Codex | 0.175.0 | app-server turn notifications, text deltas, message completion, token usage, turn completion, plus redacted auth-error (`unauthorized`), rate-limit (`account/rateLimits/updated` + `usageLimitExceeded`), and policy-error (`misalignmentPolicyViolation` + `misalignment`) fixtures | Fake Codex exercises initialize, sandbox readiness, command and `fileChange` approvals, steer and resume. Live verified: `PoC.Codex isolated-e2e` in KanbanShift's dedicated `CODEX_HOME` (`unelevated` sandbox) and full M5 `Backlog -> Done` workflow |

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

## D15 two-layer Git block verification

- **Claude Code 2.1.346 (live verified 2026-12-16):** `ClaudeCodeAgent.AlwaysDeniedTools` generates `Bash(<cmd>)` and `Bash(<cmd> *)` rules for `git push`, `git commit`, `git reset --hard`, `git clean`, `git switch`, `git branch -d`, `git branch -D`, and `git worktree remove`, passed via `--disallowedTools`. In `Live_claude_d15_two_layer_blocks_forbidden_git_commands`, Claude Code denied all three attempted commands (`git commit -m "blocked commit"`, `git push origin main`, `git reset --hard HEAD~1`) directly inside the CLI at Layer 1 (`isError: true`, `"Permission to use Bash with command ... has been denied."`), while Layer 2 (`PermissionPolicy`) remains active on host `can_use_tool` prompts (blocking wrapped/aliased variants such as `git -C … push` or `powershell -Command "git push"`).
- **Codex 0.175.0 (schema + live verified 2026-12-16):** commands and file changes route through `item/commandExecution/requestApproval` and `item/fileChange/requestApproval` into `PermissionPolicy`. `CodexAgent` caches `changes` from `item/started` (`fileChange`) by `itemId` because Codex 0.175.0's `FileChangeRequestApprovalParams` omits `changes`.

## Opt-in live verification

All live tests are skipped automatically when `CI=true` or when `KANBANSHIFT_LIVE` is unset. Set `$env:KANBANSHIFT_LIVE = 'claudeCode'`, `'codex'`, or `'all'` in PowerShell, run the desired test, and clear the variable afterwards. Codex requires a separate sign-in in KanbanShift's isolated `CODEX_HOME` (`%LOCALAPPDATA%\KanbanShift\providers\codex`).

- Minimal smoke (1 turn): `dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_provider*"`
- Claude Code D15 two-layer Git block (1 turn): `dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_claude_d15*"`
- M5 happy path `Backlog -> Done` (~5 turns per CLI, fake Jira, temp repo, simple verification command, asserts zero agent commits/pushes): `dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_workflow_runs_tiny_ticket*"`

## Additional CLI probes

Settings → Check additional CLIs runs version and help commands in a temporary folder, with the same environment filtering and process timeouts as the primary provider probes. An operator can add the two tools to PATH and set KANBANSHIFT_CLI_PROBE=1 for the Additional_cli_endpoint test. The Windows x64 probe passed with the following versions.

| CLI | Probe | Observed | Ticket sessions |
| --- | --- | --- | --- |
| [Gemini CLI](https://geminicli.com/docs/cli/headless/) 0.73.0 | --version, --help | --prompt, --output-format stream-json and --approval-mode plan | Blocked pending workspace isolation and exclusive MCP enforcement |
| [OpenCode](https://opencode.ai/docs/permissions/) 1.19.6 | --version, run --help | --format json, --agent, --pure | Blocked pending enforcement of read-only tool permissions |

These checks do not sign in or send prompts. Neither CLI has verified session transcripts or permission tests here.

## Browser workflow

In web run `npm ci`, `npx playwright install --only-shell chromium` and `npm run build`. From the repository root set `$env:KANBANSHIFT_E2E = '1'` and run `dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Browser_imports*"`. Chromium uses real loopback authentication, a fake Jira server, fake agent CLIs and temporary Git checkouts.
