# Features

KanbanShift turns Jira tickets into verified code with the AI agent you already use. You can also chat with an agent in a project without a ticket.

The [changelog](CHANGELOG.md) lists what changed in each version. [Open the demo](https://dattrong0512.github.io/kanban-shift/demo.html) to try the main parts with sample data, or [install the latest release](README.md#install).

## Board and workflow

- Import Jira tickets read-only, by project, board, link or JQL. Tickets come only from Jira.
- Seven columns from Backlog to Done, with a color and one short status per card, and a link that opens the ticket in Jira.
- Look at a card in Quick view without leaving the board. A separate list on the board shows what waits for you.
- An agent explains the ticket, plans it and writes the code. You approve the plan. Then the tests run, and a separate agent reviews the code.
- Done needs passing tests, a passing review and a formal verification of the exact current code. You can skip steps after a confirmation; a ticket without tests or review then shows **Not verified**.
- Changed, renamed or deleted existing tests need your approval.
- Start a ticket on a new local branch or worktree before the repository's first commit.
- Optional watcher for Jira updates: notify only, or change the code after a checked plan.

## Tests and evidence

- A Verification tab with every test, regressions, history and evidence: screenshot, video and trace for Playwright, results and logs for other runners.
- A cause for every failed run. AI fixes code bugs, up to three times. Everything unclear waits for you.
- Acceptance criteria with their tests, review result and your own check.
- Browser QA on demand with any agent and the Playwright CLI, for several applications and accounts.
- Formal verification of the ticket's rules with the Z3 solver before Done. You can say why it does not apply.
- Open Formal Verification and Evidence Verification settings directly from Start Ticket.
- HTML or Markdown report, and a page that shows and deletes stored evidence.

## Project chat without a ticket

- KanbanShift opens on **Chat**. Choose a project folder and work with one agent there, without Jira. No ticket or workflow is created.
- Continue an earlier chat with the same conversation and folder. A project has one active chat at a time.
- In the desktop app, Claude Code and Codex can share one live terminal with the chat.
- Project chats have no checkpoints yet. Approvals apply once or for the whole project.
- **Voice input** is optional and works in the desktop app. It needs `whisper.cpp` and a multilingual model on your computer. Speech is recognized on your computer, and the text goes into the message box for you to check and send. The [README](README.md#supported-agents) shows how to set it up.

## Lead side chat

- Ask the ticket's Lead about progress or scope while the workflow runs. Questions are read-only and do not interrupt the agents.
- The Lead can propose a code or scope change. Nothing runs until you approve that exact proposal, also with Full access.
- An approved change waits for a safe point, and KanbanShift saves a checkpoint first. A scope change goes back to the plan, which you approve again.
- A proposal expires after 24 hours by default. It also ends when the ticket, the plan or the workflow step it was based on changes.

## Agents and chat

- Claude Code, Codex, Antigravity CLI and Gemini CLI with your own sign-in. Test a provider in Settings. A long-lived Claude sign-in (`claude setup-token`) lasts one year.
- One agent or a team, separately for Implementation and Code Review: a Lead with up to ten workers. The Lead picks them, or you list them with provider, model and effort.
- Start Ticket lets you refresh the model list from the installed CLI. The live interactive terminal opens by default for supported agents, with an opt-out in the form.
- Claude Code and Codex pickers show versioned names and include supported earlier models. Codex keeps the CLI's order.
- Workers write independent parts in their own worktrees. KanbanShift merges the parts, and the Lead resolves conflicts.
- Change provider, model and effort in the chat at any time. The conversation, plan and decisions stay.
- The Agents panel shows each agent with its task, status, log, context, tokens and estimated cost.
- One line for each stretch of agent work, with every call inside, and a live list of the changed files with their line counts.
- Import project hooks and skills, then review and enable them. Type `/skill:` in ticket chat to use a trusted skill with Claude Code, Codex, or Gemini CLI.
- Live log of each step: thinking, commands, file changes and results.
- Read-only questions, code changes and scope changes in one chat. A message reaches a running turn or step at once.
- Four permission levels, from Read-only to Full access. A change works at once. Built-in rules block commits, pushes, merges and access to credentials at every level. You can turn off a rule per project after a warning. These rules do not apply inside interactive terminals, where the CLI has your own rights.
- Auto-compact at a context size you choose.
- **Chat and Terminal are two views of one process** of Claude Code or Codex. Switch at any time. Antigravity CLI and Gemini CLI have a chat without a terminal view.
- Interactive terminals for Claude Code, Codex and your shell. They go on when you close or update KanbanShift, and idle ones sleep to free memory.
- **One writer per workspace.** While a workflow writes, the chat reads. Let a change wait for the workflow, or pause it at a safe point, take over and resume it later.
- **Agents** page and system notifications: what waits for you and what the agents did, for all tickets.
- Project memory with search over past conversations.

## Workspace

- Tabs for chat, plan, changes, tests, ticket, terminal, files and pull request. Split them, resize them and find the same layout again for each ticket.
- File explorer with search, new, rename and delete, and a Monaco editor. When an agent changes a file that you edit, you compare, reload or keep yours.
- **Bring to Local:** take the work of a ticket into your main checkout as a branch, a merge or plain changes, after a preview.
- **Review comments** on lines, from you, the AI review or the pull request, in one list. Send all of them to the agent at once.
- **Checkpoints** before each turn that writes. Look at the changes since then, or go back.

## Git

- One panel for every workspace, with the next step as its main button: resolve, commit, publish, sync, push, update from the base, create the pull request.
- A ticket works on its own branch, in a separate worktree by default or in the existing checkout.
- Publish sets the upstream. Track selects an existing remote branch, and you can change or stop it later. Sync follows that upstream. Update from the base fetches its tracked remote branch when configured.
- In Git changes, select the target checkout and choose **Merge into**. Filter local branches and click a source to preview committed changes, including conflicts between tickets. Only **Merge locally** integrates that branch. The repository toggle controls local branch merges across worktrees.
- In the ticket checkout, fetch and choose **Compare tracked base**. For conflicts, **Start base merge and resolve with AI** opens a pending merge and requests Change code. Review the edits, stage resolved files, run tests and commit explicitly. To abandon that merge, stop the agent and run `git merge --abort` in the ticket worktree. Comparing another ticket instead offers compatible edits without merging it.
- **Create pull request** walks through commit, publish or track, sync and push, then creates a pull request with GitHub CLI or a merge request with GitLab CLI. Check the branches, title, description and screenshots first.
- The pull request page shows the description, commits, changes, review and CI checks. Edit it, answer and resolve review threads, read the log of a failed check, run it again or let AI fix it.
- **Merge** with the methods of the repository. KanbanShift first checks the exact commit, the approvals, the required checks and conflicts again, and says what is missing.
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

- Desktop app for Windows x64 and macOS 15 or newer. You need Git and one signed-in agent CLI, and the installer brings the rest. You can also use the same page in your browser.
- English by default, or Vietnamese. Choose at the first installation on Windows or the first start on a Mac, and change it in **Settings → General**.
- Closing the window stops nothing. The icon next to the clock opens it again or stops KanbanShift.
- Updates from GitHub Releases: check only, install when you quit, or off. An update waits until it interrupts no work. On a Mac you download it yourself, because the app is not signed yet.
- Brings the Playwright CLI and Z3 with the installer. A computer without Edge and Chrome gets a browser for QA by itself.
- Skills, hooks, MCP servers and rules per project in [`.kanbanshift/`](docs/automation.md).
- Your data stays on your computer: SQLite for tickets and chats, Windows Credential Manager or the macOS Keychain for secrets, and a backend on `127.0.0.1` only. What an agent reads goes to its provider.

## Diagnostics

- Inspect failed outbox events and retry delivery. Completed handler deliveries are recorded across restarts.
- Successful deliveries are pruned in batches. Set the retention window in days with `Outbox__RetentionDays` (default 30).

## Roadmap

- [ ] Import skills from Git repositories.
- [ ] Show a badge for tickets reopened by Jira changes.
- [ ] Linux and Windows ARM64 support (deferred).
