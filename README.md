<div align="center">

# KanbanShift

**Shift tickets into code.**

A local-first, agentic Kanban workspace for Windows. KanbanShift pulls tickets from Jira, drives them through
**Explain → Plan → Review → Implement → Test → Code Review → Done** with the AI coding agent you already have installed
(Claude Code or Codex), and keeps a human in control of workspace permissions, review questions, verification commands,
and Git delivery.

[![CI](https://github.com/Dattrong0512/kanban-shift/actions/workflows/ci.yml/badge.svg)](https://github.com/Dattrong0512/kanban-shift/actions/workflows/ci.yml)
![Platform](https://img.shields.io/badge/platform-Windows%20x64-0078D6)
![.NET](https://img.shields.io/badge/.NET-11-512BD4)
![License](https://img.shields.io/badge/license-Apache--2.0-blue)
![Status](https://img.shields.io/badge/status-pre--release%200.1-orange)

</div>

![KanbanShift board: a delivered ticket, one implementing, one waiting for the subscription session, and the backlog](docs/screenshots/board.png)

> [!WARNING]
> **Pre-release.** [Build from source](#build-from-source) on Windows x64. The npm and WinGet packages are pending publication.
> Jira access is read-only. The agent can change files in your workspace. Review permissions, verification commands and repository hooks before running a ticket.

[Features](#features) · [Build](#build-from-source) · [Workflow](#how-it-works) · [Agent support](#agent-support) · [Security](#security-model) · [Contributing](#contributing)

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
- **Plans before code.** The agent explains the ticket and writes a plan that a read-only reviewer checks against your
  acceptance criteria before any file is touched — pausing for you whenever AC needs confirmation, a reviewer asks a
  question, or Auto Update proposes a new plan.
- **Done means verified.** A ticket can only reach *Done* when tests pass, the final review approves and the workspace
  fingerprint still matches what was reviewed.
- **Your tools, your accounts.** KanbanShift launches the Claude Code / Codex CLIs you have already installed and signed
  into — subscription or API key. No proxying of your credentials, no cloud backend.
- **Local-first and light.** One `kanban-shift.exe`, SQLite on disk, ~75 MB RAM idle ([performance budget](docs/release/performance.md)), UI in your browser on `127.0.0.1`.

## How it works

```mermaid
flowchart LR
    J[Jira ticket<br/>via Atlassian MCP] --> B[Backlog]
    B -->|BeforeTicketStart:<br/>branch / worktree| E[Explain]
    E --> P[Plan]
    P --> PR{Plan Review<br/>read-only reviewer}
    PR -->|changes requested| P
    PR -->|approved| I[Implement]
    I --> T{Testing<br/>your commands}
    T -->|failed| I
    T -->|passed| CR{Code Review<br/>read-only reviewer}
    CR -->|findings| I
    CR -->|approved| D[Done<br/>commit / push from the app]
```

1. **Connect** a Git repository and Jira Cloud through Atlassian Remote MCP. Import tickets with JQL and check the numbered acceptance criteria.
2. **Choose a base.** In Start, fetch to update remote references, then choose a local branch or a remote base such as `origin/develop`. A worktree gives the ticket its own folder. Local branch mode uses the project folder.
3. **Review the plan.** Use Ask for questions. Select **Apply as code change** to edit a proposed instruction and confirm it before the agent changes files.
4. **Verify the result.** The app runs approved verification commands. Code review checks the tested workspace. Changing its content invalidates the evidence.
5. **Deliver deliberately.** Select a ticket and open Changes to see that workspace. Choose files, edit the commit message and commit. Push is a separate action. Done means verification passed.

![A ticket started with Codex runs Explain, Plan, Plan Review, Implement, Testing and Code Review, then stops at Done](docs/screenshots/workflow.gif)

### Agent support

| CLI | Authentication | Ticket capabilities |
| --- | --- | --- |
| Claude Code | CLI sign-in or an API-key profile | Streaming, approvals, workflow steps and review |
| Codex | CLI sign-in in a separate KanbanShift home, including CLI key login | App-server sessions, streaming, steering and review with Windows sandbox checks |
| Gemini CLI and OpenCode | Version and help checks only | Blocked pending permission and isolation verification |

See the [tested versions and replay instructions](docs/cli-compatibility.md). The app never switches from a subscription to API billing automatically.

## Features

Legend: ✅ done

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
| | Portable executable, `npx` launcher (SHA-256 verified, tested end-to-end) and WinGet packaging scripts (pending publication) | ✅ |
| **Projects & Git** | Add / switch / remove projects (Git detection, OneDrive/Dropbox warning) | ✅ |
| | Branch menu: ahead/behind, on-demand fetch, switch, check out remote branches, publish (never forced) | ✅ |
| | Changes panel: staged/unstaged/untracked, diff vs. HEAD and vs. merge-base, commit selected files (hooks run), push with secret scan | ✅ |
| | Live refresh from a debounced file watcher; workspace fingerprint (D6) | ✅ |
| | Local or remote base, worktree and local branch modes, ticket-specific diffs and delivery | ✅ |
| **Jira** | Atlassian Remote MCP client: OAuth 2.1 (DCR + PKCE, loopback) or API token, tokens in Credential Manager, rate-limit aware | ✅ |
| | JQL search with paging, import to Backlog, refresh: new ticket version only when title/description/AC change | ✅ |
| | AC from a custom field or a description heading (Vietnamese-aware), stable `AC-n` ids with added/changed/removed state | ✅ |
| | Read-only MCP proxy for agents at `/mcp/agent`: per-session bearer token, allowlist by tool and `executeRead` operation, forced compact/evidence views, redacted and size-limited output labelled as untrusted | ✅ |
| **Agents** | Claude Code and Codex, chat history, streaming, permission requests and rework | ✅ |
| **Workflow** | Plan and code review, testing, approval gates and manual-change detection | ✅ |
| | A rerun step continues its agent session and receives only the changed brief sections (new findings, test output, plan) | ✅ |
| | Waiting tickets say why: verification slot, workspace writer, subscription session or agent slot | ✅ |
| | A used-up subscription quota holds the next step until it resets; no automatic switch to API billing | ✅ |
| | Done cards show Uncommitted / Committed / Pushed, also after a commit or push from your own terminal | ✅ |
| **Memory** | Verified project knowledge, Vietnamese keyword search, [optional local or API embeddings](docs/poc/memory.md), suggested merges | ✅ |
| **Watcher** | Opt-in notifications or automatic planning. Implementation waits for explicit approval | ✅ |
| **Versions** | Compare requirements, acceptance criteria, plans and reviewed code or docs while Git snapshots exist | ✅ |
| **Automation** | [Project skills, trusted hooks and scoped read-only MCP tools](docs/automation.md) | ✅ |

### Watch a ticket

Open **Ticket → Jira watcher** and select Notify Only or Auto Update. The default is disabled. Polling defaults to five minutes. The watcher waits for an available workspace, debounces requirement changes for 15 minutes and respects a daily planning limit. It stops at Plan Review for **Approve & Implement**.

A comment starting with `[REQ]` or written by an account listed in the project's Jira settings contributes to the requirement text. Other comments stay in the discussion. The app parses acceptance criteria separately. It never posts comments, transitions tickets or changes fields in Jira.

The authoritative scope lives in [`SPEC.md`](SPEC.md) §0 (locked decisions D1–D31),
[`docs/IMPLEMENTATION-PLAN.md`](docs/IMPLEMENTATION-PLAN.md) and [`TASKS.md`](TASKS.md).

## Getting started

### Requirements

- Windows 10/11 **x64** (the only supported platform for now) and a modern browser.
- [Git for Windows](https://git-scm.com/download/win), plus Claude Code and/or Codex CLI installed and signed in
  in KanbanShift. Run `kanban-shift doctor` to check local prerequisites.
- Jira Cloud access for importing tickets. Keep demo data and credentials separate from production.

### Installation status

Use the [source build](#build-from-source) during pre-release. The portable ZIP, WinGet manifest templates, and `npx kanban-shift@latest` launcher are prepared in the release pipeline and pending initial publication.

When installing a published binary from GitHub Releases (see the full [installation guide](docs/release/INSTALL.md)):

1. **Verify the SHA-256 checksum** against `SHA256SUMS.txt` before running anything:
   ```powershell
   Get-FileHash .\kanban-shift-<version>-win-x64.zip -Algorithm SHA256
   ```
2. **SmartScreen / Mark-of-the-Web:** pre-release builds are not code-signed by default, so Windows may show *"Windows protected your PC"* on a browser-downloaded file. Only after the SHA-256 matches, choose **More info → Run anyway** or run `Unblock-File .\kanban-shift.exe` once.
3. **Check your environment** with `kanban-shift doctor` (verifies Windows x64, SQLite + FTS5, `sqlite-vec`, Win32 long paths, Git, Claude Code, and Codex, with fix hints).

### Open your repository directly

```powershell
# With the built executable on PATH
cd my-project
kanban-shift .
```

KanbanShift detects the Git repository you are in (even from a subfolder), offers to add it as a project and opens the
dashboard. If KanbanShift is already running, the command just opens a new tab with that suggestion.

![Onboarding: environment check, connections and project detection](docs/screenshots/onboarding.jpg)

![Workflow tab of a Done ticket: approved plan, acceptance criteria, test results and reviews](docs/screenshots/workflow.png)

![Changes tab of a ticket worktree: the branch compared with its base and the diff of the agent's file](docs/screenshots/ticket-changes.png)

![Board with imported Jira tickets and the Ticket panel showing AC changes between versions](docs/screenshots/board-ticket.jpg)

### Commands

| Command | What it does |
|---|---|
| `kanban-shift` | Start (or reuse) the local server and open the dashboard |
| `kanban-shift .` / `kanban-shift <path>` | Open the dashboard and offer to add that Git repository |
| `kanban-shift doctor` | Check Windows x64, SQLite + FTS5, `sqlite-vec`, long-path support, Git, Claude Code and Codex, with fix hints |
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
dotnet restore kanban-shift.slnx --locked-mode
Push-Location web
npm ci
npm run lint
npx vitest run
npx playwright install --only-shell chromium
npm run build
Pop-Location
dotnet build kanban-shift.slnx -c Release --no-restore
$env:KANBANSHIFT_E2E = '1'
dotnet test --solution kanban-shift.slnx -c Release --no-build
Remove-Item Env:KANBANSHIFT_E2E
```

The browser test runs against a temporary Git repository, fake Jira and fake agent processes. To refresh the README
screenshots and GIF, set `KANBANSHIFT_SCREENSHOTS` to an output folder and run the `Readme_screenshots` test; it uses the
same fake data, so no account or personal path appears in the images. [Live CLI checks](docs/cli-compatibility.md) and [local embedding checks](docs/poc/memory.md) require separate opt-in.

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
pre-release). The `release` workflow runs gitleaks, formatting, web and .NET tests (with opt-in live/model tests
skipped), npm and NuGet license checks, optional Authenticode code signing (disabled by default; enabled only when
`WINDOWS_SIGNING_CERT_BASE64` and `WINDOWS_SIGNING_CERT_PASSWORD` secrets are set), builds the exe and zip with
`tools/release/package.ps1`, verifies the `packaging/npm` launcher end-to-end against the packaged exe, checks the
[performance budget](docs/release/performance.md), and publishes the exe, zip, `SHA256SUMS.txt`, `winget-manifests.zip`
and `perf.json` to GitHub Releases. It publishes the npm launcher when `NPM_TOKEN` is set and opens a WinGet pull
request on stable tags when `WINGET_TOKEN` is set (see [`packaging/winget/README.md`](packaging/winget/README.md)).
Every release also requires the [clean-machine smoke test](docs/release/smoke-test.md).

## Architecture

```text
Browser (React 19 + Vite + Tailwind)  ──HTTP/SignalR──▶  kanban-shift.exe  (ASP.NET Core, 127.0.0.1 only)
                                                          ├─ Modules/        Projects · Git · Tickets · IssueTracking · Providers
                                                          │                  Sessions · Workflow · McpProxy · Memory · Automation · Onboarding
                                                          └─ Infrastructure/ Sqlite · Migrations · Events · Jobs · Processes · Credentials
                                                                             Realtime · Security · Redaction · Diagnostics · Hosting · Text · Windows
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
| **M5 Workflow** | State machine, plans, review gates, verification, manual-change detection, chat modes, resume delta (D24), quota pre-check (D5), waiting reasons (D17), external Git ref watch (D26) | ✅ |
| **M6 UI** | Board drag-and-drop, Markdown, diff/ANSI output, findings, accessibility | ✅ |
| **M7 Release 0.1** | Hardening, release pipeline, performance budget, PowerShell 5.1 smoke script, optional code signing | 🚧 clean-VM smoke test pending |
| **M8 Memory** | Project memory, Vietnamese FTS5 (`VietFold`), `sqlite-vec` hybrid search, optional local/API embeddings | 🚧 implemented; E5 & larger retrieval benchmarks pending |
| **M9 Watcher & Versions** | Ticket Watcher (opt-in Notify Only / Auto Update), requirement/plan/code version comparisons | ✅ |
| **M10 Automation** | Project skills, trusted hooks and scoped read-only project MCP tools ([command restrictions](docs/automation.md)) | ✅ |
| **M11 More providers** | Gemini CLI and OpenCode | 🚧 detection only; session adapters pending |
| **M12 Distribution & README** | Screenshots/GIF, `npx` launcher + E2E tests, WinGet templates, `0.1 rc → 1.0` checklist | 🚧 npm publish, WinGet submission, code-signing decision and clean-VM smoke test pending |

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
