# Features

What KanbanShift does today. The [changelog](CHANGELOG.md) lists what changed in each version. [Open the demo](https://dattrong0512.github.io/kanban-shift/demo.html) to try the main parts with sample data.

## Board and workflow

- Import Jira tickets read-only, by project, board, link or JQL.
- Seven columns from Backlog to Done, with a color and one short status per card, and a link that opens the ticket in Jira.
- An agent explains the ticket, plans it and writes the code. You approve the plan. Then the tests run, and a separate agent reviews the code.
- Done needs passing tests, a passing review and a formal verification of the exact current code. You can skip steps after a confirmation; a ticket without tests or review then shows **Not verified**.
- Changed, renamed or deleted existing tests need your approval.
- Optional watcher for Jira updates: notify only, or change the code after a checked plan.

## Tests and evidence

- A Verification tab with every test, regressions, history and evidence: screenshot, video and trace for Playwright, results and logs for other runners.
- A cause for every failed run. AI fixes code bugs, up to three times. Everything unclear waits for you.
- Acceptance criteria with their tests, review result and your own check.
- Browser QA on demand with any agent and the Playwright CLI, for several applications and accounts.
- Formal verification of the ticket's rules with the Z3 solver before Done. You can say why it does not apply.
- HTML or Markdown report, and a page that shows and deletes stored evidence.

## Agents and chat

- Claude Code, Codex, Antigravity CLI and Gemini CLI with your own sign-in. Test a provider in Settings. A long-lived Claude sign-in (`claude setup-token`) lasts one year.
- One agent or a team, separately for Implementation and Code Review: a Lead with up to ten workers. The Lead picks them, or you list them with provider, model and effort.
- Workers write independent parts in their own worktrees. KanbanShift merges the parts, and the Lead resolves conflicts.
- Change provider, model and effort in the chat at any time. The conversation, plan and decisions stay.
- The Agents panel shows each agent with its task, status, log, context, tokens and estimated cost.
- One line for each stretch of agent work, with every call inside, and a live list of the changed files with their line counts.
- Type `/` in the chat for the commands of the chosen CLI, your project and your skills.
- Live log of each step: thinking, commands, file changes and results.
- Read-only questions, code changes and scope changes in one chat. A message reaches a running turn or step at once.
- Four permission levels, from Read-only to Full access. A change works at once. Built-in denials always stay.
- Auto-compact at a context size you choose.
- Interactive terminals for Claude Code, Codex and PowerShell.
- Project memory with search over past conversations.

## Git

- Use a ticket branch in a separate worktree or in the existing checkout.
- Publish sets the upstream. Track selects an existing remote branch. Sync follows that upstream. Update from the base fetches its tracked remote branch when configured.
- In Git changes, select the target checkout and choose **Merge into**. Filter local branches and click a source to preview committed changes, including conflicts between tickets. Only **Merge locally** integrates that branch. The repository toggle controls local branch merges across worktrees.
- In the ticket checkout, fetch and choose **Compare tracked base**. For conflicts, **Start base merge and resolve with AI** opens a pending merge and requests Change code. Review the edits, stage resolved files, run tests and commit explicitly. To abandon that merge, stop the agent and run `git merge --abort` in the ticket worktree. Comparing another ticket instead offers compatible edits without merging it.
- **Create pull request** walks through commit, publish or track, sync and push, then creates a pull request with GitHub CLI or a merge request with GitLab CLI. Check the branches, title, description and screenshots first. Approval and merge stay on GitHub or GitLab.
- The pull request page shows the description, commits, changes, review and CI checks with links to failed ones.
- Side-by-side or unified diffs in Visual Studio colors, with marked words and jumps between changes. Edit a file right in the diff, show one file or all, or open a file with your editor.
- Stage, undo, commit, amend, stash, push, pull, sync, merge and conflict checks. Nothing is committed, pushed or merged on its own.
- Commits are refused while files are unresolved or have new conflict markers.
- Merge into the selected checkout after reviewing the source and target. Start conflict resolution explicitly and use the checkout to continue or abort after a restart. Ticket checkouts can request AI help through the existing Change code workflow.
- New files that you undo go to the Recycle Bin.

## Usage

- Requests, tokens and estimated API cost for the last 24 hours up to 30 days, by model, project and ticket.
- Cost by workflow step, rework per ticket and CSV export.
- Limits left of your subscriptions, one table of models, failures by reason, and paginated request and error details.

## Setup

- One portable program for Windows or macOS, or `npx kanban-shift`. Updates check their SHA-256 sums.
- Runs in the background with an icon next to the clock. Its menu opens the dashboard or stops KanbanShift.
- Installs the Playwright CLI and Z3 at the first start when they are missing.
- Skills, hooks, MCP servers and rules per project in [`.kanbanshift/`](docs/automation.md).
- Everything stays on your machine: SQLite for data, Windows Credential Manager or the macOS Keychain for secrets, `127.0.0.1` only.

## Diagnostics

- Inspect failed outbox events and retry delivery. Completed handler deliveries are recorded across restarts.
- Successful deliveries are pruned in batches. Set the retention window in days with `Outbox__RetentionDays` (default 30).

## Roadmap

- [ ] Import skills from Git repositories.
- [ ] Show a badge for tickets reopened by Jira changes.
- [ ] Linux and Windows ARM64 support (deferred).
