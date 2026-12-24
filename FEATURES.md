# Features

What KanbanShift does today. The [changelog](CHANGELOG.md) lists what changed in each version. [Open the demo](https://dattrong0512.github.io/kanban-shift/demo.html) to try the main parts with sample data.

## Board and workflow

- Import Jira tickets read-only, by project, board, link or JQL.
- Eight columns from Backlog to Done, with a color and one short status per card.
- An agent explains the ticket, plans it, reviews the plan, writes the code, tests it and reviews the code. You approve the plan.
- Done needs passing tests and a passing review of the exact current code. You can skip steps after a confirmation; a ticket without tests or review then shows **Not verified**.
- Changed, renamed or deleted existing tests need your approval.
- Optional watcher for Jira updates: notify only, or change the code after a reviewed plan.

## Tests and evidence

- A Test tab with every test, regressions, history and evidence: screenshot, video and trace for Playwright, results and logs for other runners.
- A cause for every failed run. AI fixes code bugs, up to three times. Everything unclear waits for you.
- Acceptance criteria with their tests, review result and your own check.
- Browser QA on demand with Claude Code and the Playwright CLI, for several applications and accounts.
- Formal verification of the ticket's rules with the Z3 solver.
- HTML or Markdown report, and a page that shows and deletes stored evidence.

## Agents and chat

- Claude Code, Codex and Gemini CLI with your own sign-in. Pick the agent, model and effort per ticket and per step.
- Read-only questions, code changes and scope changes in one chat. A message reaches a running turn or step at once.
- Four permission levels, from Read-only to Full access. A change works at once. Built-in denials always stay.
- Auto-compact at a context size you choose.
- Interactive terminals for Claude Code, Codex and PowerShell.
- Project memory with search over past conversations.

## Git

- A worktree or branch per ticket.
- Side-by-side or unified diffs in Visual Studio colors, with marked words and jumps between changes. Edit a file right in the diff.
- Stage, undo, commit, amend, stash, push, pull, sync, merge and conflict checks. Nothing is committed, pushed or merged on its own.
- Commit actions report unresolved files and newly staged conflict markers.
- Merge into the selected checkout after reviewing the source and target. Start conflict resolution explicitly and use the checkout to continue or abort after a restart. Ticket checkouts can request AI help through the existing Change code workflow.
- Find or create a draft PR with authenticated GitHub CLI on a published branch in the GitHub origin repository. See PR state, review decision and checks for the current PR head, with failed check links and manual refresh.
- New files that you undo go to the Recycle Bin.

## Usage

- Requests, tokens and estimated API cost for the last 24 hours up to 30 days, by model, project and ticket.
- Cost by workflow step, rework per ticket and CSV export.
- Quota of your subscriptions, model health and paginated request and error details.

## Setup

- One portable Windows executable or `npx kanban-shift`. Updates check their SHA-256 sums.
- Skills, hooks, MCP servers and rules per project in [`.kanbanshift/`](docs/automation.md).
- Everything stays on your machine: SQLite for data, Windows Credential Manager for secrets, `127.0.0.1` only.

## Diagnostics

- Inspect failed outbox events and retry delivery. Completed handler deliveries are recorded across restarts.
- Successful deliveries are pruned in batches. Set the retention window in days with `Outbox__RetentionDays` (default 30).

## Roadmap

- [ ] Import skills from Git repositories.
- [ ] Show a badge for tickets reopened by Jira changes.
- [ ] Linux, macOS, and Windows ARM64 support (deferred).
