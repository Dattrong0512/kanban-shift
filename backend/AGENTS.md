# Backend rules (C#)

Applies to `backend/` and `tests/`. The root [`AGENTS.md`](../AGENTS.md) still applies.

## Style
- Allman braces, one statement per line, braces on every `if`/`else`/`for`/`foreach`/`while` (even one-liners).
- Never write `try { … } catch { … }` on one line. Leave a blank line between logical blocks.
- `.editorconfig` enforces style in the build (`EnforceCodeStyleInBuild`; warnings are errors in CI). Run `dotnet format kanban-shift.slnx` before handing work back.

## Structure (D21)
- New code goes in the owning module under `backend/KanbanShift/Modules/<Module>/`. Shared Windows, process, SQLite, security and hosting code goes in `Infrastructure/`.
- Expose only what other modules need, in `Modules/<Module>/Contracts/`. Everything else is `internal`.
- Schema changes are new embedded migrations `NNNN_name.sql`. Never edit a migration that has shipped.
- Use the single writer connection (`db.WriteAsync`) for writes. Use ULID ids and Unix-ms timestamps.

## Processes and secrets
- Child processes go through the Job Object process manager (D9) with the environment allowlist (D4). Never use a blacklist.
- Pass all user text that may hold secrets through `SecretRedactor` before logging or storing it.

## Tests
- Tests live in `tests/KanbanShift.Tests/`, mirroring module folders. Cross-module flows go under `EndToEnd/`.
- Use the in-repo fake CLIs (`tests/FakeAgents/`) and `FakeAtlassianMcp`, never real providers. Live tests stay behind `KANBANSHIFT_LIVE*` variables (D20).
- Windows PowerShell 5.1 terminal tests are timing-sensitive: wait for the prompt or echo instead of sleeping.
