<div align="center">

<img src="web/public/favicon.svg" alt="KanbanShift logo" width="64" height="64" />

# KanbanShift

**Shift tickets into code.**

A local-first Kanban workspace for Windows that turns Jira tickets into verified code
with the AI coding agent you already use. You control agent approvals, human decisions and Git delivery.

[![npm](https://img.shields.io/npm/v/kanban-shift)](https://www.npmjs.com/package/kanban-shift)
![Platform](https://img.shields.io/badge/platform-Windows%20x64-0078D6)
![License](https://img.shields.io/badge/license-Apache--2.0-blue)

![A ticket runs Explain, Plan, Plan Review, Implement, Testing and Code Review, then stops at Done](docs/media/workflow.gif)

</div>

## Why

Running an AI agent ticket by ticket from a terminal loses context, mixes work on one branch and hides what was
actually tested. KanbanShift puts a workflow around the agent:

- **One ticket, one workspace.** Each ticket gets its own branch or Git worktree.
- **Plan before code.** The agent explains the ticket, writes a plan and passes Plan Review before touching code.
  Missing acceptance criteria, review questions and Jira requirement updates pause for your decision, and edits
  follow your chosen approval level (default: Ask every time).
- **Done means verified.** A ticket reaches Done only when required verification checks pass, the review approves and
  the code still matches what was reviewed.
- **Your agent, your account.** KanbanShift runs the Claude Code, Codex, or Gemini CLI you have signed in to. No cloud
  backend, no proxying of your credentials.

## Quick start

Requirements: Windows 10/11 x64, Git, and Claude Code, Codex, or Gemini CLI installed (Codex and Gemini CLI sign in once inside KanbanShift's isolated provider home).

```powershell
npx kanban-shift
```

Or download `kanban-shift-<version>-win-x64.zip` from [Releases](https://github.com/Dattrong0512/kanban-shift/releases),
check it against `SHA256SUMS.txt`, and run `kanban-shift.exe`. To open a repository directly:

```powershell
cd my-project
kanban-shift .
```

The dashboard opens in your browser on `127.0.0.1`. Run `kanban-shift doctor` if something is missing.

## Features

- **7-step verified pipeline**: tickets move through Explain, Plan, Plan Review, Implement, Testing, Code Review and Done with automated gates, delta session resumes and explicit waiting reasons.
- **Streaming ticket chat & approvals**: chat in Ask, Change code or Change scope mode with three workspace approval levels (Ask every time, Auto-approve edits, Full access) and two-layer Git history protection ([enforcement details](docs/cli-compatibility.md#approval-modes-and-d15-two-layer-enforcement)).
- **Read-only Jira & Ticket Watcher**: import tickets via Atlassian Remote MCP (OAuth or API token), track acceptance criteria across versions and detect requirement updates without ever modifying Jira.
- **User-controlled Git delivery**: one worktree or local branch per ticket, live diffs, selective commits, non-force push and Done delivery badges (`Uncommitted`, `Committed`, `Pushed`).
- **Project memory & trusted automation**: verified project notes supporting English and Vietnamese search (with or without diacritics) with optional embeddings, plus reviewed per-project skills, lifecycle hooks and read-only MCP tools ([automation docs](docs/automation.md)).
- **Single local executable**: one self-contained `kanban-shift.exe` (~77 MB idle RAM) with SQLite on disk, warm light/dark themes, keyboard navigation and a `Ctrl+K` command palette.

See the full list in [FEATURES.md](FEATURES.md).

## Screenshots

<details>
<summary>Warm Paper light &amp; dark themes — Board, Ticket overview, and Approval levels</summary>

**Board** ([light](docs/media/board-light.png) · [dark](docs/media/board-dark.png))

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/media/board-dark.png" />
  <source media="(prefers-color-scheme: light)" srcset="docs/media/board-light.png" />
  <img alt="KanbanShift board showing Backlog, Explain, Implement and Done tickets" src="docs/media/board-light.png" />
</picture>

**Ticket overview &amp; Git delivery** ([light](docs/media/ticket-light.png) · [dark](docs/media/ticket-dark.png))

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/media/ticket-dark.png" />
  <source media="(prefers-color-scheme: light)" srcset="docs/media/ticket-light.png" />
  <img alt="KanbanShift ticket panel showing step progress, plan, tests, code review, acceptance criteria and Git delivery" src="docs/media/ticket-light.png" />
</picture>

**Chat approval levels** ([light](docs/media/approval-menu-light.png) · [dark](docs/media/approval-menu-dark.png))

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/media/approval-menu-dark.png" />
  <source media="(prefers-color-scheme: light)" srcset="docs/media/approval-menu-light.png" />
  <img alt="KanbanShift chat composer showing Ask every time, Auto-approve edits and Full access approval levels" src="docs/media/approval-menu-light.png" />
</picture>

</details>

## Supported agents

| Agent | Chat | Workflow steps | Approval levels |
| --- | --- | --- | --- |
| Claude Code (2.1.346) | ✅ | ✅ | Ask every time · Auto-approve edits · Full access |
| Codex (0.175.0) | ✅ | ✅ | Ask every time · Auto-approve edits · Full access |
| Gemini CLI (0.74.0, ACP) | ✅ | ✅ | Ask every time · Auto-approve edits · Full access (older builds without `--acp` stay Read only) |

Tested versions and live checks: [docs/cli-compatibility.md](docs/cli-compatibility.md).

## Architecture

```mermaid
flowchart TB
    UI["Web UI<br/>React 19 · Vite · TypeScript"]

    subgraph HOST["kanban-shift.exe — Local Host (127.0.0.1 · ASP.NET Core Modular Monolith)"]
        WF["Board &amp; Workflow<br/>Workflow · Tickets · Projects · Onboarding"]
        RT["Agent Runtime &amp; Git<br/>Sessions · Providers · Git · Automation"]
        PROXY["MCP Proxy &amp; Knowledge<br/>/mcp/agent · Memory · IssueTracking"]
        DB[("SQLite (WAL)<br/>Dapper · FTS5 + VietFold · sqlite-vec")]
    end

    GIT["Git Workspaces<br/>Worktree or branch per ticket"]
    CLI["Agent CLIs (Job Object)<br/>Claude Code · Codex · Gemini CLI"]
    JIRA["Atlassian Remote MCP<br/>Jira &amp; Confluence (read-only)"]
    CRED["Windows Credential Manager<br/>OAuth tokens · API keys"]

    UI <-->|"REST + SignalR"| WF
    WF -->|"Step runs &amp; leases"| RT
    WF --> DB
    WF -->|"Jira · memory"| PROXY

    DB ~~~ GIT
    DB ~~~ CLI
    DB ~~~ JIRA
    DB ~~~ CRED

    RT -->|"Diff · fingerprint<br/>user commit / push"| GIT
    RT -->|"stdio (JSON-RPC / ACP)<br/>D4 env allowlist"| CLI
    RT --> DB
    PROXY --> DB
    PROXY <-->|"Loopback MCP<br/>per-session bearer token"| CLI
    CLI -->|"Edits &amp; shell<br/>D15 policy"| GIT
    PROXY -->|"OAuth 2.1 / API token<br/>(read-only)"| JIRA
    PROXY -.->|"Secrets"| CRED

    classDef ui fill:#EEF0FF,stroke:#4B4FC0,stroke-width:2px,color:#1C1B18
    classDef mod fill:#F7F5EF,stroke:#8F8A7E,stroke-width:1.5px,color:#1C1B18
    classDef proxy fill:#E6F4F7,stroke:#1F6F86,stroke-width:1.5px,color:#1C1B18
    classDef store fill:#E9F5EE,stroke:#2A7044,stroke-width:1.5px,color:#1C1B18
    classDef ext fill:#FDF4E3,stroke:#8C5810,stroke-width:1.5px,color:#1C1B18

    class UI ui
    class WF,RT mod
    class PROXY,CLI proxy
    class DB,GIT store
    class JIRA,CRED ext
    style HOST fill:transparent,stroke:#4B4FC0,stroke-width:1.5px,stroke-dasharray:5 3
```

### Ticket flow

```mermaid
flowchart LR
    B(["Backlog"]) --> E["1. Explain"]
    E -->|"Confirmed AC"| P["2. Plan"]
    P --> PR{{"3. Plan Review<br/>gate"}}
    PR -->|"Rework"| P
    PR -->|"Approved"| I["4. Implement<br/>workspace"]
    I --> T{{"5. Testing<br/>approved checks"}}
    T -->|"Failed"| I
    T -->|"Passed"| CR{{"6. Code Review<br/>gate"}}
    CR -->|"Findings"| I
    CR -->|"Verified"| D(["7. Done<br/>Commit &amp; Push"])
    D -.->|"Manual edit"| T
    D -.->|"Jira changed"| P

    classDef stage fill:#F7F5EF,stroke:#8F8A7E,stroke-width:1.5px,color:#1C1B18
    classDef gate fill:#EEF0FF,stroke:#4B4FC0,stroke-width:2px,color:#1C1B18
    classDef startend fill:#E9F5EE,stroke:#2A7044,stroke-width:2px,color:#1C1B18

    class E,P,I stage
    class PR,T,CR gate
    class B,D startend
```

- **Gates:** `Plan Review` requires an approved structured verdict, zero blocker/major findings and every acceptance criterion addressed before `Implement` starts. `Testing` runs user-approved commands on a fingerprinted workspace, and `Code Review` reaches `Done` only when the verdict is approved, all criteria are met and the workspace fingerprint, ticket version, workflow revision, plan version and verification config still match.
- **Human pauses (`AwaitingUser` / approvals):** the pipeline pauses when a Jira ticket has no acceptance criteria to confirm, a reviewer raises a `question` finding or unresolved disagreement, an agent requests command/edit approval, manual workspace edits invalidate test/review evidence, or a Jira update requires review.
- **Jira requirement changes:** when a refreshed or watched ticket's requirement/AC hash changes, KanbanShift creates a new ticket version and workflow revision and sends the ticket — including a `Done` ticket — back to `Plan`. In `Auto Update` mode, the watcher drafts and reviews the updated plan, then stops at `AwaitingUser` until you approve implementation.

### Technical notes

- **Tech stack:** .NET 11 ASP.NET Core backend + React 19, TypeScript and Vite frontend, targeting Windows x64.
- **Modular monolith:** single project `src/KanbanShift` with `internal` vertical-slice modules under `Modules/` communicating only via public `Contracts` facades and domain events, enforced by `ArchitectureTests`.
- **Persistence:** SQLite + Dapper with a single writer connection, ULID identifiers, Unix-millisecond timestamps and embedded transactional `NNNN_*.sql` migrations.
- **Process supervision & crash recovery:** nested Windows Job Objects (`KILL_ON_JOB_CLOSE`), `StartSuspended` process assignment and a SQLite Process Registry `(pid, creation_time)`; restarts mark active sessions `Interrupted` and unfinished tests `Aborted` without auto-resuming.
- **Workspace fingerprint:** Git tree hash computed through a temporary copy of `<gitdir>/index` (`git add -A` + `git write-tree`) without modifying the repository's real index.
- **Two-layer Git blocking:** forbidden Git history and credential commands are blocked in both Layer 1 CLI deny rules (`--disallowedTools`/`permissions.deny`, `kanbanshift.rules`, `--policy`/`--admin-policy` TOML) and Layer 2 host `PermissionPolicy`.
- **Read-only MCP Proxy:** `/mcp/agent` issues per-session in-memory bearer tokens, enforces an explicit tool/operation allowlist, redacts secrets and wraps payloads as untrusted data.
- **Project memory:** offline SQLite FTS5 + `VietFold` search by default (English and Vietnamese, with or without diacritics), with optional hybrid Reciprocal Rank Fusion over embedded `sqlite-vec` and opt-in local Model2Vec (`potion-multilingual-128M`) or an OpenAI-compatible endpoint.
- **Single-file packaging:** self-contained `kanban-shift.exe` embedding the compiled React SPA, self-hosted fonts and SHA-256-verified native SQLite libraries.

See [docs/decisions.md](docs/decisions.md) for the rationale behind every architectural decision.

## Commands

| Command | What it does |
| --- | --- |
| `kanban-shift` | Start the local server and open the dashboard |
| `kanban-shift .` | Open the dashboard and offer to add the current repository |
| `kanban-shift doctor` | Check Git, the agent CLIs and Windows settings |
| `kanban-shift status` / `stop` | Show or stop the background server |
| `kanban-shift update` | Check for a newer release |

Data lives in `%LOCALAPPDATA%\KanbanShift\`. Set `KANBANSHIFT_HOME` to use another folder.

## Security

- Listens on `127.0.0.1` only, with single-use sign-in, origin and CSRF checks and a strict CSP.
- Jira credentials and API keys are stored in Windows Credential Manager (browser sessions and agent proxy grants stay in memory, and subscription sign-in stays with the provider CLI); secrets are redacted from logs.
- Agents never see your Jira token. They use a read-only MCP proxy with a per-session key.

Report vulnerabilities through [SECURITY.md](SECURITY.md).

## Build from source

Requires .NET SDK 11 and Node.js 22.

```powershell
git clone https://github.com/Dattrong0512/kanban-shift.git
cd kanban-shift
dotnet publish src/KanbanShift/KanbanShift.csproj -c Release -o publish
.\publish\kanban-shift.exe
```

Tests: `dotnet test --solution kanban-shift.slnx`, and in `web/`: `npm ci` then `npx vitest run`.

## Contributing

All feature ideas, bug fixes and pull requests are welcome. Read [CONTRIBUTING.md](CONTRIBUTING.md) before opening a PR; if you are working with an AI coding agent, point it to [AGENTS.md](AGENTS.md).

## License

[Apache-2.0](LICENSE). Third-party licenses are listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

## Star History

[![Star History Chart](https://api.star-history.com/svg?repos=Dattrong0512/kanban-shift&type=Date)](https://star-history.com/#Dattrong0512/kanban-shift&Date)
