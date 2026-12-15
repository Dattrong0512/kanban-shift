# CLI compatibility

| CLI | Recorded version | Replay coverage | Additional offline coverage |
| --- | --- | --- | --- |
| Claude Code | 2.1.346 | stream-json init, text deltas, assistant, result and usage | Fake Claude exercises control, permissions, interruption, resume and structured output |
| Codex | 0.175.0 | app-server turn notifications, text deltas, message completion, token usage and turn completion | Fake Codex exercises initialize, sandbox readiness, approvals, steer and resume |

The JSON fixtures under `tests/KanbanShift.Tests/Fixtures` are projections of the real stream recordings from [Claude Code](poc/claude-code.md) and [Codex](poc/codex.md). They retain the event order and protocol fields used by the parsers. Identifiers are aliases, each text delta is replaced by one x, and prompts, account data, timestamps, paths and tool catalogs are removed. The fake transport answers startup and control requests. Raw logs must stay outside Git. Other versions require fresh recordings before adding them to this table.

Run the offline contract tests with `dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*Recorded_cli*"`. A replay cannot verify an active subscription, networking, or Windows sandbox setup.
