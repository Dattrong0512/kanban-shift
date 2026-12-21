# Contributing to KanbanShift

Feature ideas, bug fixes, documentation improvements, and pull requests are welcome. Discuss larger architectural changes in an issue first. KanbanShift is Apache-2.0 licensed. AI coding agents should read [`AGENTS.md`](AGENTS.md).

## Before you start

- Read [`docs/decisions.md`](docs/decisions.md) and, for UI work, [`docs/ui-guidelines.md`](docs/ui-guidelines.md).
- **Clean-room rule:** never copy code, CSS, components, assets, prompt templates, or text from AGPL projects (especially `kdlbs/kandev`).

## Setup (Windows x64)

- .NET SDK 11.0.1xx (`global.json`), Node.js 22, and Git for Windows.
- `pip install pre-commit; pre-commit install` to enable gitleaks secret scanning on commit.

## Code style

- **English only** for code, comments, UI text, errors, logs, tests, commits, and docs (Vietnamese fixtures live only in the diacritic-search allowlist).
- **C#:** Allman braces, one statement per line, braces on every control block (see [`AGENTS.md`](AGENTS.md)). Run `dotnet format kanban-shift.slnx` before committing; CI treats style warnings as errors.
- **TypeScript / React:** one statement per line, braces on every `if`, small typed components per [`docs/ui-guidelines.md`](docs/ui-guidelines.md).

## Checks

```powershell
dotnet format kanban-shift.slnx
dotnet build kanban-shift.slnx
dotnet test --solution kanban-shift.slnx
cd frontend; npm ci; npx tsc --noEmit -p .; npm run lint; npm run test -- --run; npm run build
```

For UI changes, also run the browser workflow after building the web app:

```powershell
cd frontend
npx playwright install --only-shell chromium
cd ..
$env:KANBANSHIFT_E2E = '1'
dotnet test --solution kanban-shift.slnx -c Release
```

Set `KANBANSHIFT_E2E_INSPECT_UNTIL` to a fresh absolute file path to keep visible Edge open on the sandbox Board after automated checks; create that file or close the browser to finish. Fixtures use a temporary repo, fake Jira, and fake agents.

## Build artifacts and cleanup

Generated files live under git-ignored `.artifacts/` (`publish/`, `dist/`, `test-results/`, `perf.json`, `playwright/`).

```powershell
.\tools\clean.ps1                 # clean build, test, and release artifacts
.\tools\clean.ps1 -NodeModules    # also remove node_modules directories
.\tools\clean.ps1 -WhatIf         # preview deletions
```

`tools/clean.ps1` verifies targets with `git ls-files` and never deletes tracked files.

## Pull requests and `FEATURES.md`

- Include relevant tests with behavior changes.
- Add user-visible changes under the current release or upcoming section in [`FEATURES.md`](FEATURES.md).
- Pin exact dependency versions (`Directory.Packages.props`, `frontend/package-lock.json`), use Apache-2.0-compatible licenses, and update [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md).
- Never commit credentials, tokens, `.env` files, databases, logs, or generated binaries.

## Release process

1. Add or finalize the `## vX.Y.Z (YYYY-MM-DD)` section at the top of [`FEATURES.md`](FEATURES.md) and update [`CHANGELOG.md`](CHANGELOG.md).
2. Follow [`docs/release/checklist.md`](docs/release/checklist.md) to verify and tag the release.
