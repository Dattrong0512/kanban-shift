# CLI compatibility

| CLI | Recorded version | Replay coverage | Additional offline coverage |
| --- | --- | --- | --- |
| Claude Code | 2.1.346 | stream-json init, text deltas, assistant, result and usage | Fake Claude exercises control, permissions, interruption, resume and structured output |
| Codex | 0.175.0 | app-server turn notifications, text deltas, message completion, token usage and turn completion | Fake Codex exercises initialize, sandbox readiness, approvals, steer and resume |
| Gemini CLI | 0.73.0 | Version and `--help` probe recorded on Windows x64; no live stream transcript recorded yet | Fake Gemini exercises stream-json, plan read-only refusal, policy denials, cancel, resume and exclusive MCP settings |
| OpenCode | 1.19.6 | Version and `run --help` probe recorded on Windows x64; no live stream transcript recorded yet | Fake OpenCode exercises `--format json`, read-only permission config, policy denials, cancel, resume and exclusive MCP config |

The JSON fixtures under `tests/KanbanShift.Tests/Fixtures` are projections of the real stream recordings from [Claude Code](poc/claude-code.md) and [Codex](poc/codex.md). They retain the event order and protocol fields used by the parsers. Identifiers are aliases, each text delta is replaced by one x, and prompts, account data, timestamps, paths and tool catalogs are removed. The fake transport answers startup and control requests. Raw logs must stay outside Git. Other versions require fresh recordings before adding them to this table.

Run the offline contract tests with `dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Recorded_cli*"`. A replay cannot verify an active subscription, networking, or Windows sandbox setup.

## Opt-in live smoke

Set `$env:KANBANSHIFT_LIVE = 'claudeCode'`, `'codex'`, `'gemini'` or `'opencode'` in PowerShell, then run `dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_provider*"`. This uses one read-only subscription turn in a temporary repository without project data. Remove the variable afterwards. Codex, Gemini CLI and OpenCode each run in their own KanbanShift provider home and require signing in there first. The test is skipped in CI.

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
