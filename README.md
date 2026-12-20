<div align="center">

<img src="frontend/public/favicon.svg" alt="KanbanShift logo" width="64" height="64" />

# KanbanShift

**Shift Jira tickets into verified code, with the AI agent you already use.**

[![npm](https://img.shields.io/npm/v/kanban-shift)](https://www.npmjs.com/package/kanban-shift)
![Platform](https://img.shields.io/badge/platform-Windows%20x64-0078D6)
![License](https://img.shields.io/badge/license-Apache--2.0-blue)

![A ticket runs Explain, Plan, Plan Review, Implement, Testing and Code Review, then stops at Done](docs/media/workflow.gif)

</div>

## Why

- **One ticket, one workspace.** Every ticket gets its own branch or Git worktree.
- **Plan before code.** The agent explains the ticket and passes a plan review before it edits anything.
- **Done means verified.** Your tests pass and the review approves the exact code that is in the workspace.
- **Your agent, your machine.** Runs the Claude Code, Codex or Gemini CLI you are signed in to. No cloud backend.

## Quick start

You need Windows 10/11 x64, Git and **one** of Claude Code, Codex or Gemini CLI.

> [!NOTE]
> KanbanShift currently supports **Windows x64 only**. Linux and macOS support is planned for a later release.

```powershell
npx kanban-shift
```

Or download the zip from [Releases](https://github.com/Dattrong0512/kanban-shift/releases), check it against
`SHA256SUMS.txt` and run `kanban-shift.exe`. Run `kanban-shift .` inside a repository to open it directly, and
`kanban-shift doctor` if something is missing.

## How it works

<p align="center">
  <img src="docs/media/ticket-flow.svg" alt="Backlog, Explain, Plan, Plan Review, Implement, Testing, Code Review and Done. Rework returns to Plan, failed tests and review findings return to Implement, and a Jira change sends the ticket back to Plan." width="100%" />
</p>

Plan Review, Testing and Code Review are **gates**. Work moves forward on its own and stops when it needs you:
missing acceptance criteria, a reviewer question, an approval request or a changed Jira ticket. KanbanShift never
commits or pushes; you do that from the Changes panel.

## Features

- **Verified pipeline**: seven steps with review and test gates, clear waiting reasons (`authExpired`, workspace/slot queues), inline host approval cards (`Approve` / `Deny`), and context-preserving session resume.
- **Interactive Terminal Dock**: native Windows ConPTY tabs for Claude Code and Codex with WebGL rendering under strict nonce CSP, durable metadata and `Sessions ▾` resume, 1 writable + up to 3 read-only terminals per ticket, a compact `28px` info strip (model/effort pickers, context meter, quota windows), `Activity` and `Logs`, and keyboard shortcuts (`Ctrl+Shift+F`, `Alt+1..9`, ``Alt+` ``). Structured runs enforce three approval levels and two-layer D15 Git/credential guardrails.
- **Read-only Jira**: OAuth or API token, load tickets from a project/board view (Active sprint, Backlog, Open issues), pasted link or JQL, with acceptance criteria tracking and a Ticket Watcher ([docs](docs/jira.md)).
- **Changes diff tree & Git delivery**: worktree per ticket, fast cached Git status with live worktree watching, virtualized unified/split diffs, expandable untracked folder tree, nested-repository protection, pick files to commit, merge, push, and delivery badges on Done cards.
- **Memory & Usage views**: dedicated left-rail **Memory** view with paginated **Knowledge** review, recall counters, and redacted full-text **Conversations** search (English and Vietnamese via `VietFold` FTS5, plus read-only MCP search tools), alongside a **Usage** dashboard for daily tokens, Claude-reported cost, live agent counts, and subscription quota meters, plus unified AI agent settings and `.kanbanshift/` repository manifests ([docs](docs/automation.md)).
- **One small exe**: self-contained `kanban-shift.exe`, SQLite on disk, about 77 MB of RAM when idle.

Full list by release: [FEATURES.md](FEATURES.md).

## Architecture

<p align="center">
  <img src="docs/media/architecture.svg" alt="The browser UI talks to kanban-shift.exe on 127.0.0.1. Modules share one SQLite database. Agent CLIs run as child processes, read context through a read-only MCP proxy and edit Git workspaces. Jira is read through Atlassian Remote MCP." width="100%" />
</p>

- **Modular monolith**: one .NET 11 project with internal modules that talk through small contracts, checked by architecture tests. React 19 UI.
- **SQLite**: one writer connection, embedded migrations, FTS5 and sqlite-vec for memory search.
- **Agents stay in a box**: each CLI runs in a Windows Job Object with an isolated home and a filtered environment. Git history commands are blocked both in the CLI and by the host.
- **Read-only MCP Proxy**: agents fetch ticket, plan, findings, test output, memory and skills with a per-session token. They never see your Jira credentials.
- **Verified means unchanged**: a workspace fingerprint ties test and review results to the exact code they checked.

Why each choice was made: [docs/decisions.md](docs/decisions.md).

## Supported agents

| Agent | Workflow steps | Interactive terminal | Approval levels |
| --- | --- | --- | --- |
| Claude Code 2.1.346 | ✅ | ✅ | Ask every time · Auto-approve edits · Full access |
| Codex 0.175.0 | ✅ | ✅ | Ask every time · Auto-approve edits · Full access |
| Gemini CLI 0.74.0 (ACP) | ✅ | — (structured ACP) | Ask every time · Auto-approve edits · Full access |

Install a second agent if you want a different one to review the code. Details: [docs/cli-compatibility.md](docs/cli-compatibility.md).

<details>
<summary><b>Screenshots</b>: board, ticket and approval levels in light and dark</summary>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/media/board-dark.png" />
  <source media="(prefers-color-scheme: light)" srcset="docs/media/board-light.png" />
  <img alt="KanbanShift board showing Backlog, Explain, Implement and Done tickets" src="docs/media/board-light.png" />
</picture>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/media/ticket-dark.png" />
  <source media="(prefers-color-scheme: light)" srcset="docs/media/ticket-light.png" />
  <img alt="KanbanShift ticket panel showing step progress, plan, tests, code review, acceptance criteria and Git delivery" src="docs/media/ticket-light.png" />
</picture>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/media/approval-menu-dark.png" />
  <source media="(prefers-color-scheme: light)" srcset="docs/media/approval-menu-light.png" />
  <img alt="KanbanShift approval levels menu showing Ask every time, Auto-approve edits and Full access" src="docs/media/approval-menu-light.png" />
</picture>

Separate files: board ([light](docs/media/board-light.png) · [dark](docs/media/board-dark.png)), ticket
([light](docs/media/ticket-light.png) · [dark](docs/media/ticket-dark.png)), approval levels
([light](docs/media/approval-menu-light.png) · [dark](docs/media/approval-menu-dark.png)).

</details>

<details>
<summary><b>Commands</b></summary>

| Command | What it does |
| --- | --- |
| `kanban-shift` | Start the local server and open the dashboard |
| `kanban-shift .` | Open the dashboard and offer to add the current repository |
| `kanban-shift doctor` | Check Git, the agent CLIs and Windows settings |
| `kanban-shift status` / `stop` | Show or stop the background server |
| `kanban-shift update` | Check for a newer release |

Data lives in `%LOCALAPPDATA%\KanbanShift\`. Set `KANBANSHIFT_HOME` to use another folder.

</details>

## Security

Listens on `127.0.0.1` only, with single-use sign-in, origin and CSRF checks. Jira tokens and API keys live in Windows
Credential Manager and are redacted from logs. Report vulnerabilities through [SECURITY.md](SECURITY.md).

## Build from source

Requires .NET SDK 11 and Node.js 22.

```powershell
git clone https://github.com/Dattrong0512/kanban-shift.git
cd kanban-shift
dotnet publish backend/KanbanShift/KanbanShift.csproj -c Release -o .artifacts/publish
.\.artifacts\publish\kanban-shift.exe
```

## Contributing

Ideas, fixes and new features are all welcome. Read [CONTRIBUTING.md](CONTRIBUTING.md); AI coding agents should read
[AGENTS.md](AGENTS.md).

## License

[Apache-2.0](LICENSE). Third-party licenses: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

[![Star History Chart](https://api.star-history.com/svg?repos=Dattrong0512/kanban-shift&type=Date)](https://star-history.com/#Dattrong0512/kanban-shift&Date)
