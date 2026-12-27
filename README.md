<div align="center">

<img src="frontend/public/favicon.svg" alt="KanbanShift logo" width="72" height="72" />

# KanbanShift

**Shift Jira tickets into verified code, with the AI agent you already use.**

[![CI](https://img.shields.io/github/actions/workflow/status/Dattrong0512/kanban-shift/ci.yml?branch=main&style=flat-square&label=CI&logo=githubactions&logoColor=white)](https://github.com/Dattrong0512/kanban-shift/actions/workflows/ci.yml?query=branch%3Amain)
[![Release](https://img.shields.io/github/v/release/Dattrong0512/kanban-shift?style=flat-square&label=release)](https://github.com/Dattrong0512/kanban-shift/releases/latest)
[![License](https://img.shields.io/github/license/Dattrong0512/kanban-shift?style=flat-square)](LICENSE)

[![KanbanShift demo showing the redesigned board and a ticket going from Backlog to a commit](https://github.com/Dattrong0512/kanban-shift/releases/download/v0.13.2/kanbanshift-v0.13.2-preview.webp)](https://github.com/Dattrong0512/kanban-shift/releases/download/v0.13.2/kanbanshift-v0.13.2-demo.mp4)

[![Download for Windows](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-0A84D8?style=for-the-badge&logo=data:image/svg%2bxml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHZpZXdCb3g9IjAgMCAyNCAyNCI%2BPHBhdGggZmlsbD0iI2ZmZiIgZD0iTTMgM2g4LjV2OC41SDN6TTEyLjUgM0gyMXY4LjVoLTguNXpNMyAxMi41aDguNVYyMUgzek0xMi41IDEyLjVIMjFWMjFoLTguNXoiLz48L3N2Zz4%3D)](https://github.com/Dattrong0512/kanban-shift/releases/latest)
[![Download for macOS](https://img.shields.io/badge/macOS-15%2B%20Apple%20silicon%20%26%20Intel-111111?style=for-the-badge&logo=apple&logoColor=white)](https://github.com/Dattrong0512/kanban-shift/releases/latest)

<kbd><img src="docs/media/agents/claude-code.svg" alt="" width="16" height="16" /> Claude Code</kbd> &nbsp;
<kbd><img src="docs/media/agents/codex.svg" alt="" width="16" height="16" /> Codex</kbd> &nbsp;
<kbd><img src="docs/media/agents/antigravity.svg" alt="" width="16" height="16" /> Antigravity</kbd> &nbsp;
<kbd><img src="docs/media/agents/gemini-cli.svg" alt="" width="16" height="16" /> Gemini CLI</kbd>

**[Download](https://github.com/Dattrong0512/kanban-shift/releases/latest) · [Install guide](docs/release/INSTALL.md)**

</div>

## Features

- **Jira to Done on one board.** Import tickets read-only. An agent explains, plans and writes the code, and you approve the plan.
- **Verified before Done.** Your tests, an independent AI review and a formal check must pass on the exact current code.
- **One agent or a team.** A Lead with up to ten workers, each in its own Git worktree.
- **Project automation.** Import hooks and skills for review. Run trusted lifecycle hooks or apply a skill in Claude Code, Codex, or Gemini CLI chat.
- **Dark and light workspace themes.** Follow ticket progress by workflow color and switch themes from the status bar.
- **Work goes on.** Close the window: workflows and terminal agents keep running. Open it again and you are back in the same session.
- **Chat and terminal in one.** Both views show the same Claude Code or Codex process, live.
- **One writer at a time.** Pause a workflow at a safe point, change something in the chat, then resume.
- **A workspace, not a window zoo.** Split tabs for chat, terminal, files, diffs and tests, with a Monaco editor.
- **Review like a pull request.** Comment on lines and send everything to the agent at once.
- **Git, pull requests and CI.** Publish, sync, fix failed checks with AI and merge on GitHub or GitLab. Nothing is pushed or merged without your click.
- **Evidence you can check.** Test results, screenshots, videos and traces, and Browser QA of your running app.

[All features](FEATURES.md)

## Install

1. Download the file for your computer from [the latest release](https://github.com/Dattrong0512/kanban-shift/releases/latest):

   | Computer | File ends with | Size |
   |---|---|---|
   | Windows 10 or 11, x64 | `win-x64.exe` | 198 MB |
   | Mac with Apple silicon, macOS 15+ | `mac-arm64.dmg` | 234 MB |
   | Mac with Intel, macOS 15+ | `mac-x64.dmg` | 249 MB |

2. Have Git and one signed-in agent CLI ready. KanbanShift checks both at the start. Everything else is in the installer, also Playwright, Z3 and Node.js.
3. Connect Jira, import a ticket and press **Start ticket**.

**First start:** the installers are not signed yet, so Windows and macOS ask once. The [install guide](docs/release/INSTALL.md#2-install) shows what to click and how to check the download.

**Updates** appear in the status bar and as a desktop notification when a new version is found. Open the arrow icon or **Settings → Updates** to see the changelog. Windows supports **Update & Restart**. On macOS, use the release download.

**From `npx kanban-shift` or the portable program:** stop it, then install the desktop app. Your tickets are there. Version 0.13 is the first one that comes only as this app: see [what is new](CHANGELOG.md#0130).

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
- **You decide what leaves.** No commit, push or merge without your click. Workflow agents are blocked from doing it.

[Security policy](SECURITY.md) · [Local API](docs/decisions/D12-local-api-security-and-single.md) · [Agent permissions](docs/decisions/D15-two-layer-agent-permission-policy.md)

## More

[Jira setup](docs/jira.md) · [CLI versions](docs/cli-compatibility.md) · [Automation](docs/automation.md) · [Decisions](docs/decisions.md) · [Changelog](CHANGELOG.md) · [Contributing](CONTRIBUTING.md) · [Apache-2.0](LICENSE)
