# Contributing to KanbanShift

Any feature idea, bug fix, documentation improvement, or pull request is welcome. Open an issue or PR freely, and discuss larger architectural changes in an issue first. KanbanShift is Apache-2.0 licensed.

Working with AI coding agents is welcome too — point your agent to [`AGENTS.md`](AGENTS.md) so it follows the project's architecture, style, and clean-room rules.

## Before you start

- Read [`docs/decisions.md`](docs/decisions.md) (locked architecture and safety decisions) and, for UI work, [`docs/ui-guidelines.md`](docs/ui-guidelines.md).
- **Clean-room rule:** do not copy code, CSS, components, assets, prompt templates, or text from AGPL projects (in particular `kdlbs/kandev`). Contributions derived from them will be rejected.

## Setup (Windows x64)

- .NET SDK 11.0.1xx (`global.json`), Node.js 22, and Git for Windows.
- `pip install pre-commit; pre-commit install` — runs gitleaks secret scanning on each commit.

## Code style

- **English only:** code, comments, UI strings, error messages, logs, tests, commit messages, and documentation must be in English (Vietnamese test fixtures live only in the dedicated diacritic-search allowlist).
- **C#:** Allman braces, one statement per line, and braces on every `if`/`else`/`for`/`foreach`/`while` (see [`AGENTS.md`](AGENTS.md)). CI fails on style warnings; run `dotnet format kanban-shift.slnx` before committing.
- **TypeScript / React:** one statement per line, braces on every `if`, small typed components following [`docs/ui-guidelines.md`](docs/ui-guidelines.md).

## Checks

Before committing UI changes, build the web app and run the browser workflow locally. From the repository root after the web checks below, run:

```powershell
cd frontend
npx playwright install --only-shell chromium
cd ..
$env:KANBANSHIFT_E2E = '1'
dotnet test --solution kanban-shift.slnx -c Release
```

```powershell
dotnet format kanban-shift.slnx
dotnet build kanban-shift.slnx
dotnet test --solution kanban-shift.slnx
cd frontend; npm ci; npx tsc --noEmit -p .; npm run lint; npm run test -- --run; npm run build
```

For a visible Edge session, set `KANBANSHIFT_E2E_INSPECT_UNTIL` to a fresh absolute file path before running the browser workflow. After the automated checks, Edge stays open on the sandbox Board so you can inspect it. Create the file or close the browser to finish the test. The fixture uses a temporary repository and fake Jira and agent services.

## Build artifacts and cleanup

Generated outputs are routed under `.artifacts/` (git-ignored):

- `.artifacts/publish` — `dotnet publish` single-file binary output
- `.artifacts/dist` — packaged release assets from `tools/release/package.ps1`
- `.artifacts/test-results` — .NET test runner output (configured in `Directory.Build.props`)
- `.artifacts/perf.json` — performance report from `tools/release/measure.ps1`
- `.artifacts/playwright` — Playwright reports and capture outputs

To clean generated outputs (`bin/`, `obj/`, `.artifacts/`, legacy root output folders, and stale untracked fake-agent folders):

```powershell
.\tools\clean.ps1                 # clean build, test, and release artifacts
.\tools\clean.ps1 -NodeModules    # also remove node_modules directories
.\tools\clean.ps1 -WhatIf         # preview what would be removed
```

`tools/clean.ps1` verifies every target via `git ls-files` before deleting and never deletes git-tracked files.

## Pull requests and `FEATURES.md`

- Keep changes focused and include tests (unit, integration, architecture, or Vitest/Playwright) with behaviour changes.
- **Required `FEATURES.md` update:** every PR that adds or changes user-visible behaviour must add an entry under `## Unreleased` in [`FEATURES.md`](FEATURES.md) — use `- [x]` when complete, or `- [ ]` with a short note when partial. When implementing an item from `## Planned`, move that line into `## Unreleased`. PRs with no user-visible change may note that in the PR checklist.
- **Dependencies:** pin exact versions (`Directory.Packages.props`, `frontend/package-lock.json`), use an Apache-2.0-compatible license, and record the entry in [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md).
- **Secrets and artifacts:** never commit credentials, tokens, `.env` files, databases, logs, or generated binaries.

## Release process

When cutting a release `vX.Y.Z`:

1. Rename `## Unreleased` in [`FEATURES.md`](FEATURES.md) to `## vX.Y.Z`.
2. Add a summary row for `vX.Y.Z` at the top of the `## Releases` table.
3. Add a fresh empty `## Unreleased` section above `## vX.Y.Z` for upcoming PRs.
4. Follow [`docs/release/checklist.md`](docs/release/checklist.md) to verify and tag the release.
