# Contributing to KanbanShift

Bug reports, ideas, documentation and pull requests are welcome. Please open an issue before a large change. [`FEATURES.md`](FEATURES.md) ends with a short roadmap.

## Set up

You need Windows x64 or macOS, Git, the .NET SDK from [`global.json`](global.json) and Node.js 22.

```powershell
git clone https://github.com/Dattrong0512/kanban-shift
cd kanban-shift/frontend
npm ci
npm ci --prefix ../terminal-daemon
npm ci --prefix ../desktop
npx playwright install --only-shell chromium   # only for browser tests
cd ..
pip install pre-commit
pre-commit install                             # secret scan before each commit
```

The tests use a temporary repository, a fake Jira and fake agents. You need no account and no subscription.

## Before you write code

- Read the [decision index](docs/decisions.md), and the [UI guidelines](docs/ui-guidelines.md) for UI work. Coding agents read [`AGENTS.md`](AGENTS.md).
- **Clean room:** never copy code, CSS, prompts, assets or text from AGPL projects ([D19](docs/decisions.md)).
- **English only** in code, tests, UI and docs.
- C# uses Allman braces, TypeScript one statement per line, and every `if` has braces. The build and ESLint check this.

## Check your change

```powershell
.\tools\verify.ps1         # format, lint, types, unit tests, builds, .NET tests
.\tools\verify.ps1 -E2E    # also the tests in a browser and in the desktop window
```

`-Scope web`, `-Scope desktop` or `-Scope dotnet` runs one part. `npm start --prefix desktop` opens the window with the backend from `.artifacts/publish`. `.\tools\clean.ps1` removes build output and never touches tracked files.

## Open a pull request

1. Fork the repository and branch from `main`.
2. Add a test for changed behavior. Never skip a test or raise a timeout to make it pass.
3. Add one line to [`CHANGELOG.md`](CHANGELOG.md) when users can see the change.
4. A new dependency needs an Apache-2.0-compatible license, an exact version and an entry in [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md).
5. Never commit credentials, `.env` files, databases, logs or binaries.

A maintainer reviews every pull request ([`CODEOWNERS`](.github/CODEOWNERS)) and publishes releases with the [checklist](docs/release/checklist.md). Contributions are licensed under [Apache-2.0](LICENSE).
