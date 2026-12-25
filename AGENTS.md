# AGENTS.md — rules for AI coding agents working on KanbanShift

Read the decision index [`docs/decisions.md`](docs/decisions.md) before changing code. Open a detail file in [`docs/decisions/`](docs/decisions/) only for the area you touch. Decisions win over other docs and comments; if code and a decision disagree, fix one of them in the same change.

Folder rules: [`backend/AGENTS.md`](backend/AGENTS.md) for C#, [`frontend/AGENTS.md`](frontend/AGENTS.md) for the web app.

## Hard rules
- **Clean-room (D19):** never copy code, CSS, components, assets, prompts or text from `kdlbs/kandev` or `Kangentic/kangentic` (AGPL-3.0). Do not clone them into this workspace. Write any behaviour notes in your own words.
- **License:** Apache-2.0. A new dependency needs a compatible license, an entry in `THIRD_PARTY_NOTICES.md`, and an exact pinned version (`Directory.Packages.props`, `frontend/package-lock.json`).
- **Secrets:** never commit credentials, tokens, `.env`, databases, logs or binaries. Never log tokens, cookies, `Authorization` headers or API keys. Do not read `.env` files.
- **Windows x64 and macOS (D2).** Call the system directly and ask for the platform where it matters. No platform interfaces. Code for macOS goes in `Infrastructure/MacOs/`; tests use `TestOs`.
- **English only** in code, tests and public docs. `EnglishOnlyCodeTest` fails on Vietnamese diacritics outside the sample allowlist.

## Agent permissions (default)
- You may edit files, build and run tests locally.
- **No write access?** Open a pull request from a fork, as [`CONTRIBUTING.md`](CONTRIBUTING.md) says. The next two rules are for the maintainer's own agents.
- **Push to `main`, do not wait for CI.** When a requested change is done and `verify` passes locally, commit it and push it straight to `main`. No pull request and no waiting. Check the CI run in the background from time to time. If it fails, fix the cause and push again. Never force-push.
- **Only a release needs green CI.** Tag or publish a package only when the user asks, and only on a `main` commit whose `ci` run passed.
- Do **not** tag, publish, rebase, `reset --hard`, delete branches or remove worktrees you did not create unless the user asks in this session. `.claude/settings.json` blocks the dangerous ones.
- Releasing is a separate, user-invoked procedure: the `release` skill (`.claude/skills/release/`) and [`docs/release/checklist.md`](docs/release/checklist.md).
- Product code paths never auto-commit, push or merge (D26).

## Tests are evidence
- Never skip, delete or `[Fact(Skip=…)]` a failing test, never loosen an assertion, and never raise a timeout to make a test pass. Find the cause.
- A change is done when `.\tools\verify.ps1` passes (add `-E2E` for workflow or browser changes). Report the actual result, including failures.
- Fix the bug with a test that fails before the fix when practical.

## Architecture (D21)
- One host project `backend/KanbanShift`. Modules are folders under `Modules/`; internals are `internal`; cross-module calls go only through a module's public `Contracts` namespace (facade + events). A module owns its tables and never queries another module's tables.
- `ArchitectureTests` checks: Infrastructure never references Modules, modules reference each other only through `Contracts`, unsafe hosting patterns, and single ownership of `app_settings`, `terminal_sessions` and `usage_turns`. Other table ownership is by review, not by test.
- Persistence: SQLite + Dapper, embedded `NNNN_name.sql` migrations, single writer connection, ULID ids, Unix-ms timestamps.

## Working
- Verify: `.\tools\verify.ps1` (`-Scope web|dotnet`, `-E2E`).
- Build: `dotnet build kanban-shift.slnx` · Test: `dotnet test --solution kanban-shift.slnx` · Web: `cd frontend; npm ci; npm run dev`.
- Publish: `dotnet publish backend/KanbanShift/KanbanShift.csproj -c Release -o .artifacts/publish` (builds the web app automatically).
- Clean: `.\tools\clean.ps1` removes `.artifacts/`, `bin/`, `obj/` (`-NodeModules` also removes `node_modules/`). Never keep anything you need in `.artifacts/`.
- Procedures: `.claude/skills/verify`, `release`, `handoff` (`SKILL.md`). Claude loads them as skills; Codex and other agents read the file directly. Read-only review: `.claude/agents/reviewer.md`.
- Plans for work in progress go in [`docs/plans/`](docs/plans/). Delete the plan when the work lands; record lasting choices as a decision.
- Keep this file short. Put detail in decisions, folder `AGENTS.md` files or skills.
