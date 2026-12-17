<div align="center">

<img src="web/public/favicon.svg" alt="KanbanShift logo" width="64" height="64" />

# KanbanShift

**Shift tickets into code.**

A local-first Kanban workspace for Windows that turns Jira tickets into verified code
with the AI coding agent you already use. You control agent approvals, human decisions and Git delivery.

[![CI](https://github.com/Dattrong0512/kanban-shift/actions/workflows/ci.yml/badge.svg)](https://github.com/Dattrong0512/kanban-shift/actions/workflows/ci.yml)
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

**Board and workflow**
- Explain → Plan → Plan Review → Implement → Testing → Code Review → Done, advancing through automated review and
  verification gates and pausing when human input is required.
- Waiting tickets show why they are waiting: verification slot, busy workspace, subscription limit or agent slot.
- Compatible reruns within the same revision resume the previous agent session with a delta follow-up of what changed.
- When a subscription quota limit is hit (or a reset time is known), KanbanShift stops and asks you to retry instead of auto-retrying or switching to API billing.

**Agents**
- Streaming chat per ticket in three modes: Ask, Change code and Change scope.
- Three approval levels for Claude Code, Codex, and Gemini CLI (ACP): Ask every time, Auto-approve edits, or Full access inside the ticket workspace (older Gemini CLI versions without `--acp` stay Read only).
- `git commit`, `git push`, `git merge` and `git reset --hard` are blocked for agents via direct CLI deny rules and, in host-approved modes (`Ask every time`, `Auto-approve edits`), host policy checks (see [docs/cli-compatibility.md](docs/cli-compatibility.md#approval-modes-and-d15-two-layer-enforcement) for per-CLI enforcement details).

**Jira**
- Connect with OAuth or an API token, import with JQL, and track acceptance criteria between versions.
- Ticket Watcher: notify only, or plan automatically when requirements change.
- Read-only: KanbanShift never comments on, transitions or edits Jira tickets.

**Git**
- Worktree or local branch per ticket, from a local branch or a remote base.
- Changes panel: diff against HEAD or the base, commit the files you choose, then push.
  KanbanShift never commits or pushes on its own.
- Done cards show Uncommitted, Committed or Pushed, even after you commit from your own terminal.

**Project knowledge**
- Verified project memory with Vietnamese-aware search and optional embeddings.
- Project skills, trusted hooks and scoped read-only MCP tools.
- Compare requirements, plans and reviewed code across ticket versions.

**App**
- One self-contained `kanban-shift.exe`, SQLite on disk, about 77 MB of RAM when idle.
- Warm light and dark themes, keyboard shortcuts and a command palette (`Ctrl+K`).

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
| Claude Code | ✅ | ✅ | Ask every time · Auto-approve edits · Full access |
| Codex | ✅ | ✅ | Ask every time · Auto-approve edits · Full access |
| Gemini CLI (ACP) | ✅ | ✅ | Ask every time · Auto-approve edits · Full access |

Tested versions and live checks: [docs/cli-compatibility.md](docs/cli-compatibility.md).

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

Issues and pull requests are welcome. Read [CONTRIBUTING.md](CONTRIBUTING.md) and [AGENTS.md](AGENTS.md) first.

## License

[Apache-2.0](LICENSE). Third-party licenses are listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

## Star History

[![Star History Chart](https://api.star-history.com/svg?repos=Dattrong0512/kanban-shift&type=Date)](https://star-history.com/#Dattrong0512/kanban-shift&Date)
