# AGENTS.md — rules for AI coding agents working on KanbanShift

Read [`docs/decisions.md`](docs/decisions.md) before changing code. Decisions in `docs/decisions.md` win on conflict.

## Hard rules
- **Clean-room (D19):** never copy code, CSS, components, assets, prompts or text from `kdlbs/kandev` (AGPL-3.0). Do not clone it into this workspace. Behaviour notes live only in `docs/research/`, in our own words.
- **License:** Apache-2.0. Any new dependency must have a compatible license and be added to `THIRD_PARTY_NOTICES.md`. Pin exact versions (`Directory.Packages.props`, `frontend/package-lock.json`).
- **Secrets:** never commit credentials, tokens, `.env`, databases, logs or generated binaries. Never log tokens, cookies, `Authorization` headers or API keys.
- **Windows x64 only (D2).** No cross-platform abstractions that are not needed yet.
- **No auto commit/push/merge** in product code paths without explicit user action (D26).

## Architecture (D21)
- One project `backend/KanbanShift`. Modules are folders under `Modules/`; internals are `internal`; each module exposes one small public facade + events. A module never queries another module's tables. Architecture tests enforce this.
- Persistence: SQLite + Dapper, embedded `NNNN_name.sql` migrations, single writer connection (P-2), ULID ids, Unix-ms timestamps.
- Infrastructure lives in `Infrastructure/` (Credentials, Diagnostics, Events, Hosting, Jobs, Migrations, Processes, Realtime, Redaction, Security, Sqlite, Text, Windows).

## Code style
- C#: Allman braces, one statement per line, braces on every `if`/`else`/`for`/`foreach`/`while` (even one-liners),
  no `try { … } catch { … }` on one line, blank line between logical blocks. Enforced by `.editorconfig`
  (`EnforceCodeStyleInBuild`; warnings are errors in CI). Run `dotnet format kanban-shift.slnx` before committing.
- TypeScript/React: one statement per line, braces on every `if`; keep components small and typed.

## Working
- Build: `dotnet build kanban-shift.slnx` · Test: `dotnet test --solution kanban-shift.slnx` · Web: `cd frontend; npm ci; npm run dev`.
- Publish: `dotnet publish backend/KanbanShift/KanbanShift.csproj -c Release -o .artifacts/publish` (builds the web app automatically).
- Clean: `.\tools\clean.ps1` (removes `.artifacts/`, `bin/`, `obj/`, legacy output dirs; pass `-NodeModules` to also remove `node_modules/`).
- UI work follows [`docs/ui-guidelines.md`](docs/ui-guidelines.md) (design tokens, Lucide icons, status = icon + text, keyboard access).

## Shipping code changes
- Review and test the completed change, open a pull request, wait for required CI checks, and merge into `main`.
- Bump the release version and update the changelog. Tag the verified merge commit to publish through [the release workflow](docs/release/checklist.md), then verify the new npm version with a fresh install.
- Clean up local package copies when requested. Preserve app data and previously published npm versions.
