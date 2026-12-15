<div align="center">

# KanbanShift

**Shift tickets into code.**

A local-first, agentic Kanban workspace for Windows. KanbanShift pulls tickets from Jira, drives them through
**Explain → Plan → Review → Implement → Test → Code Review → Done** with the AI coding agent you already have installed
(Claude Code or Codex), and keeps a human in control of every gate.

[![CI](https://github.com/Dattrong0512/kanban-shift/actions/workflows/ci.yml/badge.svg)](https://github.com/Dattrong0512/kanban-shift/actions/workflows/ci.yml)
![Platform](https://img.shields.io/badge/platform-Windows%20x64-0078D6)
![.NET](https://img.shields.io/badge/.NET-11-512BD4)
![License](https://img.shields.io/badge/license-Apache--2.0-blue)
![Status](https://img.shields.io/badge/status-pre--release%200.1-orange)

</div>

![KanbanShift app shell (dark theme)](docs/screenshots/m1-shell-dark.jpg)

> [!WARNING]
> **Pre-release (0.1).** The full ticket workflow runs today: Jira import, Explain → Plan → Plan Review → Implement →
> Testing → Code Review → Done with Claude Code or Codex, chat, approvals, diffs and review findings. Memory, the Ticket
> Watcher, hooks and skills come later. Expect rough edges, and do not point it at repositories you cannot afford to
> have an agent edit.

---

## Table of contents

- [Why KanbanShift](#why-kanbanshift)
- [How it works](#how-it-works)
- [Features](#features)
- [Getting started](#getting-started)
- [Development](#development)
- [Architecture](#architecture)
- [Security model](#security-model)
- [Project layout](#project-layout)
- [Roadmap](#roadmap)
- [Contributing](#contributing)
- [License](#license)

## Why KanbanShift

AI coding agents are powerful, but running them ticket by ticket from a terminal loses context, mixes work on one branch
and makes it hard to know what was actually verified. KanbanShift puts a workflow around them:

- **One ticket, one workspace.** Each ticket gets its own branch or Git worktree, created by a pre-start hook with a
  predictable slug (`PROJ-102-sua-loi-dang-nhap`, Vietnamese-aware).
- **Plans before code.** The agent explains the ticket and writes a plan; you (and a second reviewer agent) approve it
  before any file is touched.
- **Done means verified.** A ticket can only reach *Done* when tests pass, the final review approves and the workspace
  fingerprint still matches what was reviewed.
- **Your tools, your accounts.** KanbanShift launches the Claude Code / Codex CLIs you have already installed and signed
  into — subscription or API key. No proxying of your credentials, no cloud backend.
- **Local-first and light.** One `kanban-shift.exe`, SQLite on disk, ~70 MB RAM idle, UI in your browser on `127.0.0.1`.

## How it works

```mermaid
flowchart LR
    J[Jira ticket<br/>via Atlassian MCP] --> B[Backlog]
    B -->|BeforeTicketStart:<br/>branch / worktree| E[Explain]
    E --> P[Plan]
    P --> PR{Plan Review<br/>agent + you}
    PR -->|changes requested| P
    PR -->|approved| I[Implement]
    I --> T{Testing<br/>your commands}
    T -->|failed| I
    T -->|passed| CR{Code Review<br/>agent + you}
    CR -->|findings| I
    CR -->|approved| D[Done<br/>commit / push from the app]
```

1. **Connect** a local Git repository and a Jira project (Atlassian Remote MCP, OAuth or API token).
2. **Import** tickets; acceptance criteria are extracted with stable IDs (`AC-1`, `AC-2`, …).
3. **Start** a ticket: KanbanShift prepares a branch or worktree and spawns the selected agent CLI in it.
4. **Watch and steer** in the ticket chat: streamed messages, tool calls, terminal output, diffs and approval requests.
5. **Gate** each step: plan review, verification commands, final code review — retries are bounded.
6. **Deliver** with the commit/push dialog. Nothing is ever committed, pushed or merged without your click.

## Features

Legend: ✅ done · 🚧 in progress · 🗓️ planned

| Area | Feature | Status |
|---|---|---|
| **Foundation** | Single-file `kanban-shift.exe` (self-contained, embedded web UI and fonts) | ✅ |
| | Single instance: second launch opens a new signed-in tab instead of a new server | ✅ |
| | SQLite (WAL) + embedded migrations, single-writer gate, ULID ids | ✅ |
| | Event store + transactional outbox + realtime batching over SignalR | ✅ |
| | Persistent job queue with retries | ✅ |
| | Process Manager: Windows Job Objects, process registry, crash cleanup, env scrubbing | ✅ |
| | Windows Credential Manager storage, secret redaction in logs | ✅ |
| | App shell: dark/light themes, resizable panels, keyboard shortcuts | ✅ |
| **Onboarding & CLI** | Environment check, `kanban-shift .` repository detection, `doctor` / `status` / `stop` / `update` | ✅ |
| | Install via npx launcher, WinGet manifest or portable EXE (release pipeline) | ✅ |
| **Projects & Git** | Add / switch / remove projects (Git detection, OneDrive/Dropbox warning) | ✅ |
| | Branch menu: ahead/behind, on-demand fetch, switch, check out remote branches, publish (never forced) | ✅ |
| | Changes panel: staged/unstaged/untracked, diff vs. HEAD and vs. merge-base, commit selected files (hooks run), push with secret scan | ✅ |
| | Live refresh from a debounced file watcher; workspace fingerprint (D6) | ✅ |
| | Worktree or local-branch per ticket, Vietnamese-aware branch slugs (API; dialog arrives with tickets) | 🚧 M2/M5 |
| **Jira** | Atlassian Remote MCP client: OAuth 2.1 (DCR + PKCE, loopback) or API token, tokens in Credential Manager, rate-limit aware | ✅ |
| | JQL search with paging, import to Backlog, refresh: new ticket version only when title/description/AC change | ✅ |
| | AC from a custom field or a description heading (Vietnamese-aware), stable `AC-n` ids with added/changed/removed state | ✅ |
| | Read-only MCP proxy for agents at `/mcp/agent`: per-session bearer token, allowlist by tool and `executeRead` operation, forced compact/evidence views, redacted and size-limited output labelled as untrusted | ✅ |
| **Agents** | Claude Code and Codex adapters, subscription and API-key profiles | 🗓️ M4 |
| | Streaming chat, steering, cancel/resume, replay after reload | 🗓️ M4 |
| | Three-level permission policy with in-app approval requests | 🗓️ M4 |
| **Workflow** | Full state machine, plan/code review gates, verification, rework via chat | 🗓️ M5+ |
| **Phase 2** | Semantic memory (FTS5 + sqlite-vec), ticket watcher, version history, more CLIs | 🗓️ |

The authoritative scope lives in [`SPEC.md`](SPEC.md) §0 (locked decisions D1–D31),
[`docs/IMPLEMENTATION-PLAN.md`](docs/IMPLEMENTATION-PLAN.md) and [`TASKS.md`](TASKS.md).

## Getting started

### Requirements

- Windows 10/11 **x64** (the only supported platform for now) and a modern browser.
- [Git for Windows](https://git-scm.com/download/win), plus Claude Code and/or Codex CLI installed and signed in
  (needed from M4 on — `kanban-shift doctor` tells you what is missing).

### Install — pick one

> [!NOTE]
> The first public release is not published yet. Until then, use [Build from source](#build-from-source); the commands
> below work as soon as a `v*` tag is released.

**1. npx — recommended for developers** (no clone, no build, no .NET):

```powershell
npx kanban-shift@latest
```

The npm package is a tiny launcher: it downloads the matching `kanban-shift.exe` once into
`%LOCALAPPDATA%\KanbanShift\bin\<version>\` and verifies its SHA-256 against the checksum shipped in the npm package.

**2. WinGet** (no Node.js; updates through Windows Package Manager):

```powershell
winget install Dattrong0512.KanbanShift
kanban-shift
```

**3. Portable** — download `kanban-shift-<version>-win-x64.zip` (or the bare `.exe`) from
[GitHub Releases](https://github.com/Dattrong0512/kanban-shift/releases), check it against `SHA256SUMS.txt`, extract it,
then double-click `kanban-shift.exe` or run `.\kanban-shift.exe`. The exe is not code-signed yet, so SmartScreen may ask
you to confirm. [`docs/release/INSTALL.md`](docs/release/INSTALL.md) (also inside the zip) covers checksums,
SmartScreen, data and log locations, troubleshooting and uninstalling.

### Open your repository directly

```powershell
cd my-project
npx kanban-shift@latest .
```

KanbanShift detects the Git repository you are in (even from a subfolder), offers to add it as a project and opens the
dashboard. If KanbanShift is already running, the command just opens a new tab with that suggestion.

![Onboarding: environment check, connections and project detection](docs/screenshots/onboarding.jpg)

![Changes panel: branch menu, working-tree files, live diff, commit and publish](docs/screenshots/changes-panel.jpg)

![Board with imported Jira tickets and the Ticket panel showing AC changes between versions](docs/screenshots/board-ticket.jpg)

### Commands

| Command | What it does |
|---|---|
| `kanban-shift` | Start (or reuse) the local server and open the dashboard |
| `kanban-shift .` / `kanban-shift <path>` | Open the dashboard and offer to add that Git repository |
| `kanban-shift doctor` | Check Windows x64, long-path support, Git, Claude Code and Codex, with fix hints |
| `kanban-shift status` | Show whether the background server is running (URL, PID, memory, data folder) |
| `kanban-shift stop` | Stop the server safely — agent processes are cleaned up with it |
| `kanban-shift update` | Check GitHub Releases and print the right update command for npx / WinGet / portable |
| `kanban-shift --version` | Print the version |
| `kanban-shift --help` | Show help |
| `--no-browser` | Start without opening a tab |

Exit codes: `0` ok · `1` problem · `2` usage error · `3` not running. Data lives in `%LOCALAPPDATA%\KanbanShift\`
(database, logs, worktrees); set `KANBANSHIFT_HOME` to use another folder.

### Build from source

Prerequisites: [.NET SDK 11.0.101+](https://dotnet.microsoft.com/) and Node.js 22+.

```powershell
git clone https://github.com/Dattrong0512/kanban-shift.git
cd kanban-shift
dotnet publish src/KanbanShift/KanbanShift.csproj -c Release -o publish   # also builds the web UI
.\publish\kanban-shift.exe
```

## Development

```powershell
dotnet build kanban-shift.slnx
dotnet test --solution kanban-shift.slnx          # xUnit v3 on Microsoft.Testing.Platform
cd web; npm ci; npm run lint; npm test -- --run; npm run build
```

UI development with hot reload:

```powershell
dotnet run --project src/KanbanShift -- --no-browser   # backend on http://127.0.0.1:7420
cd web; npm run dev                                     # Vite on http://127.0.0.1:5173, proxies /api and /hubs
```

Launch `kanban-shift` a second time (or open the sign-in tab it prints) to get a session cookie; the cookie is scoped to
`127.0.0.1`, so the Vite origin reuses it.

Before contributing, read [`AGENTS.md`](AGENTS.md) and [`CONTRIBUTING.md`](CONTRIBUTING.md).
Install the secret-scanning hook with `pip install pre-commit && pre-commit install`.

### Releasing

Follow [`docs/release/checklist.md`](docs/release/checklist.md). Push a tag `vX.Y.Z` (or `vX.Y.Z-rc.1` for a
pre-release). The `release` workflow runs gitleaks, the npm and NuGet license checks and all tests, builds the exe and
zip with `tools/release/package.ps1`, checks the [performance budget](docs/release/performance.md), and publishes the
exe, zip, `SHA256SUMS.txt` and WinGet manifests to GitHub Releases. It publishes the npm launcher when the `NPM_TOKEN`
secret is set and opens the WinGet pull request when `WINGET_TOKEN` is set
(see [`packaging/winget/README.md`](packaging/winget/README.md)). Every release also needs the
[clean-machine smoke test](docs/release/smoke-test.md).

## Architecture

```text
Browser (React 19 + Vite + Tailwind)  ──HTTP/SignalR──▶  kanban-shift.exe  (ASP.NET Core, 127.0.0.1 only)
                                                          ├─ Modules/        Projects · Git · Tickets · IssueTracking · Workflows
                                                          │                  Verification · Review · Providers · Sessions · Chat
                                                          │                  Mcp · Context · Hooks · Settings
                                                          └─ Infrastructure/ Sqlite · Events · Jobs · Processes · Credentials
                                                                             Realtime · Security · Redaction · Text · Windows
                                                                │                         │
                                                       SQLite (WAL, FTS5)     agent CLIs (Claude Code, Codex) in Job Objects
```

- **Modular monolith (D21).** One project; each module is a folder with internal implementation and one small public
  facade plus events. Modules never query each other's tables — architecture tests enforce it.
- **Persistence.** SQLite + Dapper, numbered SQL migrations embedded in the binary, a single writer connection,
  Unix-millisecond timestamps and ULID ids.
- **Events.** Domain events are written in the same transaction as state (outbox), dispatched in-process and pushed to
  the browser in 50 ms batches per ticket/project group; clients replay with `afterSeq` after reconnecting.
- **Processes.** The app puts itself into a Job Object at startup; each agent session gets a nested job. Children are
  spawned suspended, assigned, then resumed, so nothing outlives the app — even when it is killed from Task Manager.

## Security model

KanbanShift runs a local web server, so it treats the browser as an untrusted network client:

- Listens on **`127.0.0.1` only**; the `Host` header must match exactly (DNS-rebinding defence); no CORS.
- **Bootstrap sign-in:** the exe opens `/auth#t=<single-use token>` (60 s, in the URL fragment so it never reaches
  server logs). The page swaps it for an `HttpOnly`, `SameSite=Strict` session cookie and removes it from the address bar.
- `Origin` checks on every mutating request and on the SignalR hub, plus a per-session CSRF header.
- Strict CSP (`default-src 'self'`, no inline script/style, no `data:` fonts), `frame-ancestors 'none'`, `no-referrer`.
- Single-instance Named Mutex and a current-user-only Named Pipe that can only ask the instance to open a tab — it
  never returns a token.
- **Agents never get your Atlassian token.** They talk to the read-only Agent MCP Proxy (`/mcp/agent`) with a random
  per-session bearer token (only its hash is kept in memory). Requests carrying an `Origin` header are refused, write and
  discovery tools are never exposed, and every result is redacted, truncated and marked as untrusted data.
- Credentials live in **Windows Credential Manager**, never in the database or config files; tokens, cookies,
  `Authorization` headers and API keys are redacted from logs. Agent child processes get a scrubbed environment.

Found a vulnerability? Please follow [`SECURITY.md`](SECURITY.md) instead of opening a public issue.

## Project layout

```text
src/KanbanShift/        ASP.NET Core host → kanban-shift.exe (Modules/, Infrastructure/, Program.cs)
web/                    React + TypeScript UI, built into src/KanbanShift/wwwroot and embedded on publish
tests/KanbanShift.Tests unit, integration, architecture and security tests (xUnit v3)
packaging/npm           `npx kanban-shift` launcher (downloads + verifies the exe)
packaging/winget        WinGet manifest templates rendered by the release workflow
tools/poc/              Phase 0 proof-of-concept apps (not shipped); results in docs/poc/
docs/                   implementation plan, PoC reports, screenshots
SPEC.md · TASKS.md      product spec (locked decisions D1–D31) and task checklist
```

## Roadmap

| Milestone | Scope | Status |
|---|---|---|
| Phase 0 | Verification PoCs: Claude Code, Codex, Atlassian MCP, packaging, process, fingerprint | ✅ |
| **M1 Foundation** | Host, security, SQLite, events/outbox/jobs, process manager, credentials, app shell | ✅ |
| **M2 Projects & Git** | Projects, branches, diff, commit/push, fingerprint, worktrees | ✅ |
| **M3 Jira MCP** | MCP client, Jira connection, import/refresh, AC parser, board + ticket panel, agent MCP proxy | ✅ |
| **M4 Providers & Chat** | Claude Code / Codex adapters, sessions, streaming chat, approvals | ✅ |
| **M5 Workflow** | State machine, plans, review gates, verification, manual-change detection, chat modes | ✅ |
| **M6 UI** | Board drag-and-drop, Markdown, diff/ANSI output, findings, accessibility | ✅ |
| M7 Release 0.1 | Hardening, release pipeline, performance budget, clean-machine smoke test | 🚧 smoke test pending |
| Phase 2 | Memory, ticket watcher, versions, hooks/skills, more providers | 🗓️ |

## Contributing

Issues and pull requests are welcome. Please read [`CONTRIBUTING.md`](CONTRIBUTING.md) first. In short:

- Keep changes inside the module boundaries described in [`AGENTS.md`](AGENTS.md).
- Pin exact dependency versions and record new third-party licenses in [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md).
- **Clean-room rule:** KanbanShift is inspired by other agentic Kanban tools but contains none of their code, styles,
  assets or text. Do not paste code from AGPL or other incompatibly licensed projects.
- Never commit secrets, databases, logs or binaries — CI runs gitleaks and a license check.

## License

[Apache License 2.0](LICENSE). Third-party components and their licenses are listed in
[`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md).
