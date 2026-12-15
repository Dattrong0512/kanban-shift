# CLI compatibility

| CLI | Recorded version | Replay coverage | Additional offline coverage |
| --- | --- | --- | --- |
| Claude Code | 2.1.346 | stream-json init, text deltas, assistant, result and usage | Fake Claude exercises control, permissions, interruption, resume and structured output |
| Codex | 0.175.0 | app-server turn notifications, text deltas, message completion, token usage and turn completion | Fake Codex exercises initialize, sandbox readiness, approvals, steer and resume |

The JSON fixtures under `tests/KanbanShift.Tests/Fixtures` are projections of the real stream recordings from [Claude Code](poc/claude-code.md) and [Codex](poc/codex.md). They retain the event order and protocol fields used by the parsers. Identifiers are aliases, each text delta is replaced by one x, and prompts, account data, timestamps, paths and tool catalogs are removed. The fake transport answers startup and control requests. Raw logs must stay outside Git. Other versions require fresh recordings before adding them to this table.

Run the offline contract tests with `dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Recorded_cli*"`. A replay cannot verify an active subscription, networking, or Windows sandbox setup.

## Opt-in live smoke

Set `$env:KANBANSHIFT_LIVE = 'claudeCode'` or `'codex'` in PowerShell, then run `dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Live_provider*"`. This uses one subscription turn in a temporary repository without project data. Remove the variable afterwards. Codex requires a separate login from KanbanShift settings. The test is skipped in CI.

## Additional CLI probes

Settings → Check additional CLIs runs version and help commands in a temporary folder, with the same environment filtering and process timeouts as the primary provider probes. An operator can add the two tools to PATH and set KANBANSHIFT_CLI_PROBE=1 for the Additional_cli_endpoint test. The Windows x64 probe passed with the following versions.

| CLI | Probe | Observed | Ticket sessions |
| --- | --- | --- | --- |
| [Gemini CLI](https://geminicli.com/docs/cli/headless/) 0.73.0 | --version, --help | --prompt, --output-format stream-json and --approval-mode plan | Blocked pending workspace isolation and exclusive MCP enforcement |
| [OpenCode](https://opencode.ai/docs/permissions/) 1.19.6 | --version, run --help | --format json, --agent, --pure | Blocked pending enforcement of read-only tool permissions |

These checks do not sign in or send prompts. Neither CLI has verified session transcripts or permission tests here.

## Browser workflow

In web run `npm ci`, `npx playwright install --only-shell chromium` and `npm run build`. From the repository root set `$env:KANBANSHIFT_E2E = '1'` and run `dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Browser_imports*"`. Chromium uses real loopback authentication, a fake Jira server, fake agent CLIs and temporary Git checkouts.
