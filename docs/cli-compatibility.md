# CLI compatibility

| CLI | Recorded version | Replay coverage | Live & offline verification |
| --- | --- | --- | --- |
| Claude Code | `2.1.346` | `stream-json` init, deltas, assistant, result, usage, plus redacted auth (`401`/`authentication_error`), rate-limit (`rate_limit_event` + `429`), and policy (`403`/`oauth_org_not_allowed`) fixtures | Fake Claude covers control, permissions, interrupt, resume, and structured output. Live verified: D15 two-layer Git blocks (`git commit`, `git push`, `git reset --hard`) and full `Backlog -> Done` workflow |
| Codex | `0.175.0` | `app-server` turn notifications, deltas, completion, token usage, plus redacted auth (`unauthorized`), rate-limit (`account/rateLimits/updated` + `usageLimitExceeded`), and policy (`misalignmentPolicyViolation` + `misalignment`) fixtures | Fake Codex covers initialize, sandbox readiness, command/`fileChange` approvals, steer, and resume. Live verified via [`LiveProviderTest.cs`](../tests/KanbanShift.Tests/Providers/LiveProviderTest.cs) in isolated `CODEX_HOME` (`unelevated` sandbox, [D5](decisions.md#d5-subscription-authentication-and-safeguards)) |
| Gemini CLI | `0.74.0` | Version, `--help`, `--acp` JSON-RPC 2.0 `initialize`, and `--policy`/`--admin-policy` TOML rules verified on Windows x64 | Fake Gemini covers persistent `--acp`, all 3 approval modes, Layer 1 TOML + Layer 2 `PermissionPolicy` D15 blocks, exclusive MCP, and full `Backlog -> Done` workflow with fenced JSON structured output (plus legacy headless read-only fallback) |

OpenCode support was dropped. Redacted fixtures under `tests/KanbanShift.Tests/Fixtures` keep event order and parser fields only (no raw logs, prompts, or credentials). Run offline replay tests with:

```powershell
dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Recorded_cli*"
```

## Structured error and quota classification (D5)

`ProviderSignals` classifies failed turns from structured protocol fields first and falls back to text matching only when structured fields are absent or generic (`other`/`unknown`).

| Provider | Signal / field | Classification | Evidence status |
| --- | --- | --- | --- |
| Claude Code `2.1.346` | `rate_limit_event.rate_limit_info` (`status`, `resetsAt`, `rateLimitType`, `isUsingOverage`, `unifiedWindows.{five_hour,seven_day}`) | Quota (`Limited` when `rejected` and `!isUsingOverage`); `rate_limited` on failing turn | Live observed (`PoC-Claude` F12) |
| Claude Code `2.1.346` | `assistant`/`result`: `error: "authentication_failed"`, `api_error_status: 401`, `api_error_type: "authentication_error"`, `terminal_reason: "api_error"`, `is_error: true` | `auth_expired` | Live observed (dummy invalid key) |
| Claude Code `2.1.346` | `assistant.error` (`rate_limit`, `oauth_org_not_allowed`, `account_on_hold`, `verification_required`, `billing_error`, `cloud_credential_error`, `invalid_request`, `model_not_found`, `server_error`, `overloaded`, `max_output_tokens`), `api_error_type`, `api_error_status` (`429`/`403`), `result.subtype` (`error_max_*`) | `rate_limited`, `provider_policy`, `auth_expired`, or `agent_error` | Official SDK/API schema fixtures |
| Codex `0.175.0` | `account/rateLimits/read` & `updated` (`primary`/`secondary` `usedPercent`, `windowDurationMins`, `resetsAt`, `planType`) | Quota (`5h`/`7d` windows) | Live observed |
| Codex `0.175.0` | `TurnError.codexErrorInfo` (`unauthorized`, `usageLimitExceeded`, `rateLimitExceeded`, `*SpendLimitExceeded`, `sessionBudgetExceeded`, `cyberPolicy`, `bioPolicy`, `misalignmentPolicyViolation`, `inferenceHookDenied`, `httpStatusCode` `401`/`429`/`403`, `contextWindowExceeded`, `modelNotFound`, `policyCapacityUnavailable`, `sandboxError`), `TurnError.misalignment`, `ErrorNotification` (`willRetry: false`), `rateLimitReachedType`, `spendControlReached` | `auth_expired`, `rate_limited`, `provider_policy`, or `agent_error` | Official generated CLI schema fixtures |
| All | Message-text regexes (`OAuth`/`/login`/`Invalid API key`, `usage limit`/`429`/`quota exceeded`, `permission_error`/`account suspended`/`terms of service`) | Fallback only | Fallback |

## Approval modes and D15 two-layer enforcement

Read-only chat (`Ask`) and read-only workflow steps (`Explain`, `Plan`, `CodeReview`) always enforce **Read only** regardless of project default. Interactive terminals use ConPTY and the CLI's own prompts (D33).

| Provider | Version | `Ask every time` (`ask`, default) | `Auto-approve edits` (`autoEdits`) | `Full access` (`fullAccess`, per-project confirm) | `Read only` (`readOnly`) | Next-turn switch | D15 Layer 1 (CLI) + Layer 2 (Host) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Claude Code | `2.1.346` | `--permission-mode manual --permission-prompts host --permission-prompt-tool stdio --allow-dangerously-skip-permissions` + host prompts | `--permission-mode acceptEdits` (same host flags); auto-allows workspace edits, prompts on non-allowlisted commands | `--permission-mode bypassPermissions` (never `--dangerously-skip-permissions`) | `--tools Read,Grep,Glob --permission-mode dontAsk --permission-prompts none` | `control_request` `set_permission_mode` | L1: `--disallowedTools` + `--settings` `permissions.deny` (`Bash`/`PowerShell` commands, `.git/**`, credential paths), enforced before bypass. L2: `PermissionPolicy` on `can_use_tool` (catches wrapped/aliased commands) |
| Codex | `0.175.0` | `sandbox: "workspace-write"`, `approvalsReviewer: "user"`, `approvalPolicy: "untrusted"` + host prompts | Same flags; auto-accepts workspace `fileChange`, prompts on non-allowlisted commands | `sandbox: "workspace-write"` (never `danger-full-access`), `approvalsReviewer: "user"`, `approvalPolicy: "never"` | `sandbox: "read-only"`, `approvalsReviewer: "user"`, `approvalPolicy: "never"`, `sandboxPolicy: { "type": "readOnly" }` | `turn/start` `approvalPolicy` | L1: `$CODEX_HOME\rules\kanbanshift.rules` Starlark `decision="forbidden"` (checked via `codex execpolicy check`) + `workspace-write` sandbox (`.git` read-only, `networkAccess: false`). L2: `PermissionPolicy` on `untrusted` callbacks (caches `changes` from `item/started`; `"never"` emits no callbacks) |
| Gemini CLI | `0.74.0` | `--acp --approval-mode default --policy <d15.toml> --admin-policy <d15.toml>` + host prompts | `--approval-mode auto_edit` (in-workspace edits allowed; shell asks host) | `--approval-mode yolo` (never bypasses Layer 1 TOML) | `--approval-mode plan`, read-only TOML, `tools.exclude: ["write_file", "replace", "run_shell_command"]`, `security.blockGitExtensions: true` | ACP `session/set_mode` (`default`/`autoEdit`/`yolo`) | L1: user-only TOML policy at User (`4.999`, `--policy`) & Admin (`5.999`, `--admin-policy`) tiers overriding `yolo` (`1.998`), blocking D15 Git/credential commands (`commandPrefix` + RE2 `commandRegex`), `.git`/credentials, and plan-mode tools; `enablePermanentToolApproval: false`, `disableAlwaysAllow: true`. L2: `session/request_permission` → `PermissionPolicy` (`proceed_once`/`cancel` only) |

Blocked D15 commands across all three include `git push`, `git commit`, `git merge`, `git rebase`, `git cherry-pick`, `git reset --hard`, `git clean`, `git switch`, `git checkout`, destructive `git branch`/`git worktree` ops, `git update-ref`, `git filter-branch`/`filter-repo`, `git credential`, `cmdkey`, `vaultcmd`, and pipe-to-shell.

## Gemini CLI (0.74.0)

- **Required probe flags:** ACP mode requires `--acp`, `--approval-mode` (`plan`, `auto_edit`, `yolo`), `--policy` (plus `--admin-policy` when present), and `--allowed-mcp-server-names`. Older builds without `--acp` fall back to **Read only** when `--prompt`, `--output-format stream-json`, `--approval-mode plan`, and `--allowed-mcp-server-names` are detected.
- **ACP session:** persistent JSON-RPC 2.0 NDJSON process spawned in a Windows Job Object (`initialize` → `session/new` or `session/load` → `session/prompt` → `session/update`, `session/set_mode`, `session/cancel`). Workflow steps append the JSON Schema to `GEMINI_SYSTEM_MD` and extract strict raw/fenced JSON via `GeminiCliAgent.TryExtractStructuredOutput` + `StepContracts` (no native `--json-schema` flag).
- **Isolation:** `GEMINI_CLI_HOME` points to `%LOCALAPPDATA%\KanbanShift\providers\gemini` (never `~/.gemini`); `GEMINI_CLI_SYSTEM_SETTINGS_PATH` and TOML policy files are user-only temporary files deleted on exit; MCP bearer tokens never appear on the command line; environment uses the D4 allowlist (no API key fallback, no in-app login button, concurrency capped at 1 active session per provider).
- **Capability summary:** ACP `0.74.0` supports Ask, Write, workflow steps, all 3 approval modes, D11 fenced-JSON structured output, and host approvals (no live steering). Older non-ACP builds support read-only Ask only.

## Model discovery and probe cache

- **Codex reasoning efforts:** read per model from `app-server` `model/list` (`minimal`, `low`, `medium`, `high`, `xhigh`, `max`, `ultra`, `persistent`), passed via `-c model_reasoning_effort=...`.
- **Gemini models & thinking:** probed via `gemini models list -o json` (works signed out; custom executable paths persisted in `app_settings`). Gemini CLI has no `--effort` flag — thinking config belongs in its `modelConfigs.customOverrides` settings, so pickers show disabled `"Set by Gemini CLI"`. `agy models` lists models with their effort in the id; its Claude models are left out, because Claude Code has the newest ones.
- **Cache invalidation:** `providers` stores `cli_file_size`, `cli_mtime_ms`, `probe_schema_version` (`4`), and `detected_at`. Changing binary size/mtime, schema version, or the 4-hour TTL triggers a coalesced background re-probe.
- **Current models first:** a model is `older` when its list has a newer generation of the same family, or when `ModelReleases` names it as replaced by its provider. Claude and Codex pickers also show supported earlier models. The Lead still selects from current models, and an older CLI default moves to the newest model of its family. Claude Code before `2.1.354` does not know Opus 5.6 and Sonnet 5.6, so KanbanShift asks for `claude update`. When the installed Claude Code reports the hosted aliases, KanbanShift includes earlier explicit model IDs checked with `--model` and `initialize` on `2.1.358`.

## Opt-in live and browser checks

Live tests in [`LiveProviderTest.cs`](../tests/KanbanShift.Tests/Providers/LiveProviderTest.cs) skip when `CI=true` or `KANBANSHIFT_LIVE` is unset. Sign in first inside isolated homes (`%LOCALAPPDATA%\KanbanShift\providers\<provider>` for Codex/Gemini), set `$env:KANBANSHIFT_LIVE = 'claudeCode' | 'codex' | 'gemini' | 'all'`, run, and clear afterwards:

```powershell
dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_provider_answers_in_an_isolated_temporary_repository*"
dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_ask_every_time_prompts_and_deny_leaves_file_untouched*"
dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_claude_d15_two_layer_blocks_forbidden_git_commands*"
dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_workflow_runs_tiny_ticket_from_backlog_to_done*"
```

With `gemini` on `PATH`, set `KANBANSHIFT_CLI_PROBE=1` for `Additional_cli_endpoint`. For browser E2E, run `cd frontend; npm ci; npx playwright install --only-shell chromium; npm run build`, then from root set `$env:KANBANSHIFT_E2E = '1'` and run `dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Browser_imports*"`.
