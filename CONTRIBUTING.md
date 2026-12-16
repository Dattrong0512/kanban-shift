# Contributing to KanbanShift

Thanks for helping! KanbanShift is Apache-2.0 licensed.

## Before you start
- Read `SPEC.md` §0 and `docs/IMPLEMENTATION-PLAN.md`. Discuss larger changes in an issue first.
- **Clean-room rule:** do not copy code, styles, assets, prompts or text from AGPL projects (in particular `kdlbs/kandev`). Contributions derived from them will be rejected.

## Setup (Windows x64)
- .NET SDK 11.0.1xx (`global.json`), Node.js 22, Git for Windows.
- `pip install pre-commit; pre-commit install` — runs gitleaks secret scanning on each commit.

## Code style
Readable over compact: Allman braces, one statement per line, braces on every `if` (see `AGENTS.md`). The build fails
in CI on style violations; `dotnet format kanban-shift.slnx` fixes most of them.

## Checks
```powershell
dotnet build kanban-shift.slnx
dotnet test --solution kanban-shift.slnx
cd web; npm ci; npm run lint; npm run test -- --run
```

## Pull requests
- Keep changes focused; add tests (unit/integration/architecture) with behaviour changes.
- New dependencies: exact version pin, compatible license, entry in `THIRD_PARTY_NOTICES.md`.
- Never commit secrets, databases, logs or build outputs.
