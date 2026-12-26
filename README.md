<div align="center">

<img src="frontend/public/favicon.svg" alt="KanbanShift logo" width="64" height="64" />

# KanbanShift

**Shift Jira tickets into verified code, with the AI agent you already use.**

[![npm](https://img.shields.io/npm/v/kanban-shift)](https://www.npmjs.com/package/kanban-shift)
![Platform](https://img.shields.io/badge/platform-Windows%20x64%20%7C%20macOS-0078D6)
![License](https://img.shields.io/badge/license-Apache--2.0-blue)

**Works with**

<kbd><img src="docs/media/agents/claude-code.svg" alt="" width="16" height="16" /> Claude Code</kbd> &nbsp;
<kbd><img src="docs/media/agents/codex.svg" alt="" width="16" height="16" /> Codex</kbd> &nbsp;
<kbd><img src="docs/media/agents/antigravity.svg" alt="" width="16" height="16" /> Antigravity</kbd> &nbsp;
<kbd><img src="docs/media/agents/gemini-cli.svg" alt="" width="16" height="16" /> Gemini CLI</kbd>

</div>

## Why

- **Starts from your Jira ticket.** Its acceptance criteria follow the work from the plan to the tests and the review.
- **Verified before Done.** Your approved tests and a code review must pass on the exact current code. Changes to existing tests need your approval.
- **Evidence you can check.** Every test with its result, screenshot, video and trace, and a report you can export.
- **One agent or a team.** Workers write independent parts in parallel, each in its own worktree. Several reviewers check the result without seeing each other's conclusions.
- **Isolated local worktrees.** Use a ticket branch in a separate worktree or work in the existing checkout.
- **Your agent, your machine.** Runs Claude Code, Codex, Antigravity CLI or Gemini CLI with the sign-in of your computer, for code, reviews and Browser QA. Jira tickets are read-only.
- **See the work as it happens.** Thinking, commands and output appear live in the ticket, next to the changed files with their line counts.

"Verified" means that these checks passed on this exact code. It does not prove that the code is correct: tests can miss a case, and the review is done by an AI agent. Read the diff before you merge.

## Try it in the browser

[**Open the interactive demo**](https://dattrong0512.github.io/kanban-shift/demo.html): it is the real app with a recording of sample data. Open SHOP-21, press **Start ticket** and follow it from Backlog to the commit. Nothing to install.

[![KanbanShift demo: a finished ticket with its steps, a side-by-side diff with code colors, and the Git panel](docs/media/demo-preview.png)](https://dattrong0512.github.io/kanban-shift/demo.html)

## Quick start

Requires **Windows 10/11 x64** or **macOS 15+** (Apple silicon or Intel), Git, and one signed-in CLI. Node.js 18+ is needed only for `npx`.

```powershell
npx kanban-shift
```

Or download the [portable program](https://github.com/Dattrong0512/kanban-shift/releases) and follow the [install guide](docs/release/INSTALL.md). Run `kanban-shift .` inside a repo to open it directly, or `kanban-shift doctor` to check prerequisites.

KanbanShift runs in the background, without a terminal window. **To stop it, right-click its icon next to the clock and choose Stop KanbanShift.** On a Mac the icon is in the menu bar. The same menu opens the dashboard again.

Data lives under `%LOCALAPPDATA%\KanbanShift`, or `~/Library/Application Support/KanbanShift` on a Mac (override with `KANBANSHIFT_HOME`). The first start adds a **KanbanShift** desktop shortcut (an app in `~/Applications` on a Mac) and installs the Playwright CLI and Z3 into that folder when they are missing.

## How it works

1. **Import from Jira:** connect read-only via OAuth 2.1 or API token, pick your **Site**, choose a project or paste a board/issue link, then **Load** and **Import** tickets into Backlog.
2. **Let the agent work.** One agent explains, plans and writes the code, or it leads a team of up to ten workers. You can send it a message or change its model in the chat at any time. Claude Code, Codex and your shell also open as interactive terminals.
3. **Approve the plan.** Double-click a ticket to open its workspace. Ask questions in read-only chat, click a paragraph of the plan to edit it, then approve it. When the agent has a question, **Answer & implement** also allows the code changes.
4. **Verify and deliver.** Tests, an independent code review and a check of the rules with Z3 run before Done. Read the diff in **Changes**, then commit, publish the branch and create a pull request with screenshots on GitHub (`gh`) or a merge request on GitLab (`glab`). The ticket shows its reviews and CI checks.

For Jira updates, open **Ticket → Advanced → Jira watcher**. **Manual** only notifies you. **Auto change code** lets an eligible update proceed through planning and implementation. It never commits, pushes or merges.

Both diagrams below are interactive. Click one to open it.

### Ticket workflow

[![KanbanShift ticket workflow from Backlog to Done with rejection loops, waiting states, and human Git delivery](docs/media/workflow-preview.png)](https://dattrong0512.github.io/kanban-shift/guide.html#workflow)

### System architecture

[![Hand-drawn KanbanShift architecture: Jira import, agent run, Browser QA and interactive terminal go from the browser through the local app to Atlassian, the agent CLIs, Playwright, Z3, the Git workspace and GitHub, with SQLite events pushed back to the browser](docs/media/architecture-preview.png)](https://dattrong0512.github.io/kanban-shift/guide.html#architecture)

## Reference

- [CLI compatibility](docs/cli-compatibility.md) — Claude Code `2.1.346`, Codex `0.175.0`, Gemini CLI `0.74.0`.
- [Jira setup](docs/jira.md) — OAuth/API token, board views, link paste, and custom JQL.
- [Features](FEATURES.md) · [Changelog](CHANGELOG.md) · [Decisions](docs/decisions.md) · [Automation](docs/automation.md)

## Contributing

Issues and pull requests are welcome. [Contributing](CONTRIBUTING.md) explains the setup and the checks. Tests need no account and no subscription.

[Apache-2.0](LICENSE) · [Security](SECURITY.md)
