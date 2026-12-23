# Features

What KanbanShift does today. The [changelog](CHANGELOG.md) lists what changed in each version. [Open the demo](https://dattrong0512.github.io/kanban-shift/demo.html) to try the main parts with sample data.

## Board and workflow

- Import Jira tickets read-only, by project, board, link or JQL.
- Eight columns from Backlog to Done, with a color and one short status per card.
- An agent explains the ticket, plans it, reviews the plan, writes the code, tests it and reviews the code. You approve the plan.
- Done needs passing tests and a passing review of the exact current code.
- Optional watcher for Jira updates: notify only, or change the code after a reviewed plan.

## Agents and chat

- Claude Code, Codex and Gemini CLI with your own sign-in. Pick the agent, model and effort per ticket and per step.
- Read-only questions, code changes and scope changes in one chat. A message reaches a running turn or step at once.
- Four permission levels, from Read-only to Full access. A change works at once. Built-in denials always stay.
- Auto-compact at a context size you choose.
- Interactive terminals for Claude Code, Codex and PowerShell.
- Project memory with search over past conversations.

## Git

- A worktree or branch per ticket.
- Side-by-side or unified diffs with code colors, marked words and jumps between changes.
- Stage, undo, commit, amend, stash, push, pull, sync, merge and conflict checks. Nothing is committed, pushed or merged on its own.
- New files that you undo go to the Recycle Bin.

## Usage

- Requests, tokens and estimated API cost for the last 24 hours up to 30 days, by model, project and ticket.
- Quota of your subscriptions, model health and recent errors.

## Setup

- One portable Windows executable or `npx kanban-shift`. Updates check their SHA-256 sums.
- Skills, hooks, MCP servers and rules per project in [`.kanbanshift/`](docs/automation.md).
- Everything stays on your machine: SQLite for data, Windows Credential Manager for secrets, `127.0.0.1` only.

## Roadmap

- [ ] Import skills from Git repositories.
- [ ] Show a badge for tickets reopened by Jira changes.
- [ ] Linux, macOS, and Windows ARM64 support (deferred).
