<div align="center">

<img src="frontend/public/favicon.svg" alt="KanbanShift logo" width="64" height="64" />

# KanbanShift

**Shift Jira tickets into verified code, with the AI agent you already use.**

[![npm](https://img.shields.io/npm/v/kanban-shift)](https://www.npmjs.com/package/kanban-shift)
![Platform](https://img.shields.io/badge/platform-Windows%20x64-0078D6)
![License](https://img.shields.io/badge/license-Apache--2.0-blue)

</div>

## Why

- **Isolated local worktrees.** Each ticket gets a local Git worktree or branch.
- **Verified before Done.** Approved tests and code review must pass on the exact current workspace fingerprint.
- **Your agent, your machine.** Runs Claude Code, Codex, or Gemini CLI on your machine and imports Jira tickets read-only.

## Quick start

Requires **Windows 10/11 x64**, Git, and one signed-in CLI. Node.js 18+ is needed only for `npx`.

```powershell
npx kanban-shift
```

Or download the [portable ZIP](https://github.com/Dattrong0512/kanban-shift/releases) and follow the [install guide](docs/release/INSTALL.md). Run `kanban-shift .` inside a repo to open it directly, or `kanban-shift doctor` to check prerequisites.

Data lives under `%LOCALAPPDATA%\KanbanShift` (override with `KANBANSHIFT_HOME`). The first interactive launch adds a **KanbanShift** desktop shortcut for default settings.

## How it works

1. **Import from Jira:** connect read-only via OAuth 2.1 or API token, pick your **Site**, choose a project or paste a board/issue link, then **Load** and **Import** tickets into Backlog.
2. **Choose live CLI modes:** workflow steps run over structured stdio/`--acp` with D15 guardrails; interactive Claude Code and Codex tabs open native Windows ConPTY terminals with the CLI's own prompts.
3. **Discuss the plan.** Click a ticket once for a preview on the right or double-click to open its chat workspace. Ask follow-up questions in read-only chat. Click a paragraph to edit it. When Plan Review needs a decision, choose **Answer & implement** to authorize implementation once the revised plan passes review.
4. **Verify and deliver.** Review the current diff in **Changes**. In **Git changes**, select the ticket worktree or **Main** before staging and committing. Push and quick merge are separate actions. No pull request is required.

For Jira updates, open **Ticket → Advanced → Jira watcher**. **Manual** only notifies you. **Auto change code** lets an eligible update proceed through planning, review and implementation. It never commits, pushes or merges. Older auto-plan settings still stop for approval. Ticket history compares requirements. Use Git for code history.

Open the [diagram chooser](https://dattrong0512.github.io/kanban-shift/) to view either interactive diagram in a new tab.

### Ticket workflow

[![KanbanShift ticket workflow from Backlog to Done with rejection loops, waiting states, and human Git delivery](docs/media/workflow-preview.png)](https://dattrong0512.github.io/kanban-shift/guide.html#workflow)

### System architecture

[![Hand-drawn KanbanShift architecture: Jira import, agent run, and interactive terminal go from the browser through the local app to Atlassian, the agent CLIs, and the Git workspace, with SQLite events pushed back to the browser](docs/media/architecture-preview.png)](https://dattrong0512.github.io/kanban-shift/guide.html#architecture)

## Reference

- [CLI compatibility](docs/cli-compatibility.md) — Claude Code `2.1.346`, Codex `0.175.0`, Gemini CLI `0.74.0`.
- [Jira setup](docs/jira.md) — OAuth/API token, board views, link paste, and custom JQL.
- [Features](FEATURES.md) · [Changelog](CHANGELOG.md) · [Decisions](docs/decisions.md) · [Automation](docs/automation.md)

[Apache-2.0](LICENSE) · [Security](SECURITY.md) · [Contributing](CONTRIBUTING.md)
