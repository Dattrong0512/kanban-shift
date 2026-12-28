<div align="center">

<img src="frontend/public/favicon.svg" alt="KanbanShift logo" width="72" height="72" />

# KanbanShift

**Turn Jira tickets into verified code, with the AI agent you already use.**

A local desktop app that takes a Jira ticket through plan, code, tests and review.<br />
You approve the plan, and KanbanShift pushes or merges nothing without your click.

[![CI](https://img.shields.io/github/actions/workflow/status/Dattrong0512/kanban-shift/ci.yml?branch=main&style=flat-square&label=CI&logo=githubactions&logoColor=white)](https://github.com/Dattrong0512/kanban-shift/actions/workflows/ci.yml?query=branch%3Amain)
[![Release](https://img.shields.io/github/v/release/Dattrong0512/kanban-shift?style=flat-square&label=release)](https://github.com/Dattrong0512/kanban-shift/releases/latest)
[![License](https://img.shields.io/github/license/Dattrong0512/kanban-shift?style=flat-square)](LICENSE)

[![Download for Windows](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-0A84D8?style=for-the-badge&logo=data:image/svg%2bxml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHZpZXdCb3g9IjAgMCAyNCAyNCI%2BPHBhdGggZmlsbD0iI2ZmZiIgZD0iTTMgM2g4LjV2OC41SDN6TTEyLjUgM0gyMXY4LjVoLTguNXpNMyAxMi41aDguNVYyMUgzek0xMi41IDEyLjVIMjFWMjFoLTguNXoiLz48L3N2Zz4%3D)](https://github.com/Dattrong0512/kanban-shift/releases/latest)
[![Download for macOS](https://img.shields.io/badge/macOS-15%2B%20Apple%20silicon%20%26%20Intel-111111?style=for-the-badge&logo=apple&logoColor=white)](https://github.com/Dattrong0512/kanban-shift/releases/latest)

[![KanbanShift demo preview with sample data. Click to watch the video.](docs/media/demo.webp)](https://raw.githubusercontent.com/Dattrong0512/kanban-shift/main/docs/media/demo.mp4)

**[Try the interactive demo](https://dattrong0512.github.io/kanban-shift/demo.html) · [Watch 30-second video](https://raw.githubusercontent.com/Dattrong0512/kanban-shift/main/docs/media/demo.mp4) · [Install guide](docs/release/INSTALL.md) · [All features](FEATURES.md)**

The demo uses sample data: choose **Board**, double-click **SHOP-21** in Backlog, then **Start ticket**.

<kbd><img src="docs/media/agents/claude-code.svg" alt="" width="16" height="16" /> Claude Code</kbd> &nbsp;
<kbd><img src="docs/media/agents/codex.svg" alt="" width="16" height="16" /> Codex</kbd> &nbsp;
<kbd><img src="docs/media/agents/antigravity.svg" alt="" width="16" height="16" /> Antigravity</kbd> &nbsp;
<kbd><img src="docs/media/agents/gemini-cli.svg" alt="" width="16" height="16" /> Gemini CLI</kbd>

</div>

## Install

You need Git and one installed, signed-in agent CLI: Claude Code, Codex, Antigravity CLI or Gemini CLI. The installer brings everything else, so you need no .NET, Node.js or database.

1. Download the file for your computer from [the latest release](https://github.com/Dattrong0512/kanban-shift/releases/latest):

   | Computer | File ends with |
   |---|---|
   | Windows 10 or 11, x64 | `win-x64.exe` |
   | Mac with Apple silicon, macOS 15+ | `mac-arm64.dmg` |
   | Mac with Intel, macOS 15+ | `mac-x64.dmg` |

2. Install and open it. **The installers are not signed yet**, so Windows and macOS show a warning. The [install guide](docs/release/INSTALL.md#2-install) shows how to check the download and what to click.
3. Keep **English**, the default, or choose **Vietnamese**. Windows asks in the installer, macOS at the first start. You can change it later in **Settings → General**.
4. Add a local Git repository. Then connect Jira, import a ticket and press **Start ticket**. To start without Jira, open **Chat**.

**Updates:** the status bar shows a new version. On Windows, use **Update & Restart**. On a Mac, download it from the release page.

**Coming from `npx kanban-shift` or the portable program?** Stop it, then install the desktop app. Your tickets are still there. See [what changed](CHANGELOG.md#0130).

## Features

- **Jira first.** Import tickets by project, board, link or JQL, and follow them on a seven-column board from Backlog to Done. KanbanShift never changes anything in Jira.
- **Chat without a ticket.** Work with one agent in a project folder. This needs no Jira connection.
- **A plan you approve.** An agent explains the ticket and plans the change. You approve the plan before it writes code.
- **Verified before Done.** Your tests and a separate AI review must pass on the exact current code, followed by a formal check of the ticket's rules. If you skip tests or review, the ticket shows **Not verified**.
- **Ask the Lead while it works.** Questions in the ticket's side chat are read-only. A proposed code or scope change needs your approval, then waits for a safe point.
- **One agent or a team.** A Lead can work with up to ten workers. Workers that write code each get their own Git worktree.
- **Git stays in your hands.** A ticket starts in a separate worktree by default. Review diffs, commit, open pull requests, fix failed checks and merge on GitHub or GitLab.
- **Work goes on.** Close the window, and workflows and terminal agents keep running.

[All features](FEATURES.md)

## Supported agents

| Agent | Chat and workflow | Shared live terminal |
|---|---|---|
| Claude Code | Yes | Yes |
| Codex | Yes | Yes |
| Antigravity CLI | Yes | No |
| Gemini CLI | Yes | No |

With a shared terminal, Chat and Terminal show the same running process. Agents use your own sign-in. See [CLI compatibility](docs/cli-compatibility.md).

**Voice input** is optional and works in the project chat of the desktop app. Speech is turned into text on your computer. It needs:

- **`whisper.cpp`.** On Windows, add the folder with `whisper-cli.exe` to `PATH`. On a Mac, run `brew install whisper-cpp`.
- **A multilingual model.** KanbanShift can download one after you confirm, or you import a file with its SHA-256 checksum. English-only `.en` models do not work.

## How it works

[![Ticket workflow from Backlog to Done, with the ways back and the points that wait for you](docs/media/workflow-preview.png)](https://dattrong0512.github.io/kanban-shift/guide.html#workflow)

"Verified" means that these checks passed on this exact code. Tests can miss a case and the reviewer is an AI, so read the diff before you merge.

## Architecture

[![The desktop window, the local backend and the terminal daemon, with Jira, the agent CLIs, Git and SQLite](docs/media/architecture-preview.png)](https://dattrong0512.github.io/kanban-shift/guide.html#architecture)

Three programs in one installer: the window, the backend that runs your workflows, and the daemon that keeps the terminals. The window and the backend can restart while the agents in the terminals go on.

## Privacy & Security

- **Local-first.** The backend listens only on `127.0.0.1`. Tickets, plans, chats and results stay in SQLite on your computer.
- **No KanbanShift account, server or telemetry.** What an agent reads goes to its provider, with your own sign-in.
- **Jira is read-only.** KanbanShift never comments, edits or moves an issue.
- **Secrets stay in the system.** Jira and provider keys are in Windows Credential Manager or the macOS Keychain, never in the database, and are removed from logs.
- **You start every delivery.** KanbanShift commits to your branches, pushes and merges only when you click. Built-in rules block chat and workflow agents from doing it. You can turn off a rule per project after a warning.
- **Interactive terminals are different.** There the agent CLI has your own rights. Its own prompts apply, not the built-in rules of KanbanShift.

[Security policy](SECURITY.md) · [Local API](docs/decisions/D12-local-api-security-and-single.md) · [Agent permissions](docs/decisions/D15-two-layer-agent-permission-policy.md)

## Known Limitations

- **Tickets come only from Jira.** See [the decision](docs/decisions/D28-jira-only-tickets.md).
- **Project chats** have no checkpoints yet. Approvals there apply once or for the whole project.
- **The Mac app** cannot update itself until it is signed.
- **Linux and Windows ARM64** are not supported yet.

## Local Development

```powershell
# Backend build
dotnet build kanban-shift.slnx

# Frontend dev server
cd frontend; npm ci; npm run dev

# Terminal daemon build
cd terminal-daemon; npm ci; npm run build

# Desktop window (Electron)
cd desktop; npm ci; npm run start

# Publish backend + built web app
dotnet publish backend/KanbanShift/KanbanShift.csproj -c Release -o .artifacts/publish
```

## Verification

```powershell
.\tools\verify.ps1                 # frontend, terminal daemon, desktop and backend
.\tools\verify.ps1 -Scope web      # frontend lint, typecheck, unit tests, build
.\tools\verify.ps1 -Scope desktop  # terminal daemon and desktop typecheck and tests
.\tools\verify.ps1 -Scope dotnet   # whitespace format check, Release build and tests
.\tools\verify.ps1 -E2E            # also run browser and desktop-window E2E tests (KANBANSHIFT_E2E=1)
```

Logs are written to `.artifacts/verify/<step>.log`. Run `.\tools\clean.ps1` to remove `.artifacts/`, `bin/` and `obj/` (add `-NodeModules` to remove `node_modules/`).

The live dictation test is opt-in: `npm run test:live` in `desktop/` needs a local `whisper-cli`, a model with its SHA-256 checksum, sample audio and the expected transcript.

## More

[Jira setup](docs/jira.md) · [CLI versions](docs/cli-compatibility.md) · [Automation](docs/automation.md) · [Decisions](docs/decisions.md) · [Changelog](CHANGELOG.md) · [Contributing](CONTRIBUTING.md) · [Apache-2.0](LICENSE)
