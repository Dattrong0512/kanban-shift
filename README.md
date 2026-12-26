<div align="center">

<img src="frontend/public/favicon.svg" alt="KanbanShift logo" width="72" height="72" />

# KanbanShift

**Shift Jira tickets into verified code, with the AI agent you already use.**

[![Download for Windows](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-0A84D8?style=for-the-badge&logo=data:image/svg%2bxml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHZpZXdCb3g9IjAgMCAyNCAyNCI%2BPHBhdGggZmlsbD0iI2ZmZiIgZD0iTTMgM2g4LjV2OC41SDN6TTEyLjUgM0gyMXY4LjVoLTguNXpNMyAxMi41aDguNVYyMUgzek0xMi41IDEyLjVIMjFWMjFoLTguNXoiLz48L3N2Zz4%3D)](https://github.com/Dattrong0512/kanban-shift/releases/latest)
[![Download for macOS](https://img.shields.io/badge/macOS-15%2B%20Apple%20silicon%20%26%20Intel-111111?style=for-the-badge&logo=apple&logoColor=white)](https://github.com/Dattrong0512/kanban-shift/releases/latest)

<kbd><img src="docs/media/agents/claude-code.svg" alt="" width="16" height="16" /> Claude Code</kbd> &nbsp;
<kbd><img src="docs/media/agents/codex.svg" alt="" width="16" height="16" /> Codex</kbd> &nbsp;
<kbd><img src="docs/media/agents/antigravity.svg" alt="" width="16" height="16" /> Antigravity</kbd> &nbsp;
<kbd><img src="docs/media/agents/gemini-cli.svg" alt="" width="16" height="16" /> Gemini CLI</kbd>

**[Download](https://github.com/Dattrong0512/kanban-shift/releases/latest) · [Try the demo](https://dattrong0512.github.io/kanban-shift/demo.html) · [Install guide](docs/release/INSTALL.md)**

</div>

[![The workspace of a ticket: chat with the agent, a side-by-side diff and the Git panel](docs/media/workspace.png)](https://dattrong0512.github.io/kanban-shift/demo.html)

## Features

- **Jira to Done on one board.** Import tickets read-only. An agent explains, plans and writes the code, and you approve the plan.
- **Verified before Done.** Your tests, an independent AI review and a formal check must pass on the exact current code.
- **One agent or a team.** A Lead with up to ten workers, each in its own Git worktree.
- **Work goes on.** Close the window: workflows and terminal agents keep running. Open it again and you are back in the same session.
- **Chat and terminal in one.** Both views show the same Claude Code or Codex process, live.
- **One writer at a time.** Pause a workflow at a safe point, change something in the chat, then resume.
- **A workspace, not a window zoo.** Split tabs for chat, terminal, files, diffs and tests, with a Monaco editor.
- **Review like a pull request.** Comment on lines and send everything to the agent at once.
- **Git, pull requests and CI.** Publish, sync, fix failed checks with AI and merge on GitHub or GitLab. Nothing is pushed or merged without your click.
- **Evidence you can check.** Test results, screenshots, videos and traces, and Browser QA of your running app.
- **Yours.** Your own CLI sign-in, data in SQLite on your computer, no KanbanShift account.

| | |
|---|---|
| ![The board with seven columns from Backlog to Done](docs/media/board.png) | ![What needs you and what the agents did](docs/media/agents.png) |
| **Board** | **Agents** |
| ![Tests, acceptance criteria and evidence of a ticket](docs/media/verification.png) | ![Tokens, cost and limits of your subscriptions](docs/media/usage.png) |
| **Verification** | **Usage** |

[All features](FEATURES.md)

## Install

1. Download the installer from [GitHub Releases](https://github.com/Dattrong0512/kanban-shift/releases/latest): `.exe` for Windows, `.dmg` for macOS.
2. You also need Git and one signed-in agent CLI. KanbanShift checks both at the start.
3. Connect Jira, import a ticket and press **Start ticket**.

The installers are not signed yet, so Windows and macOS ask once. The [install guide](docs/release/INSTALL.md) shows how to check the download. Updates come from the app: **Settings → Updates**.

## How it works

[![Ticket workflow from Backlog to Done, with the ways back and the points that wait for you](docs/media/workflow-preview.png)](https://dattrong0512.github.io/kanban-shift/guide.html#workflow)

"Verified" means that these checks passed on this exact code. Tests can miss a case and the reviewer is an AI, so read the diff before you merge.

## More

[Jira setup](docs/jira.md) · [CLI versions](docs/cli-compatibility.md) · [Automation](docs/automation.md) · [Architecture](https://dattrong0512.github.io/kanban-shift/guide.html#architecture) · [Decisions](docs/decisions.md) · [Changelog](CHANGELOG.md) · [Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) · [Apache-2.0](LICENSE)
