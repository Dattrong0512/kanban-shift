# Changelog

## 0.14.0

- **Chat without a ticket.** KanbanShift opens on **Chat**. Work with one agent in a project folder, without Jira, and continue an earlier chat later. Claude Code and Codex can share a live terminal with the chat.
- **Ask the Lead while it works.** Questions in the ticket's side chat are read-only. A proposed code or scope change runs only after you approve it, at a safe point and after a checkpoint.
- **New navigation.** Chat, Jira, Board, Agents, Usage and Settings are in the sidebar. Memory opens from Chat or with `Ctrl+K`.
- **Clearer board.** Look at a card in **Quick view**, and see in **Needs you** what waits for you.
- **Tools in the ticket workspace.** A bar on the right shows or hides chat, plan, files, changes, terminal, tests and the agent team. New tickets can open with only the chat.
- **English or Vietnamese.** Choose in the Windows installer or at the first start on a Mac, and change it in **Settings → General**. Some screens are still only in English.
- **Voice input** in the project chat of the desktop app. Speech is recognized on your computer. It is optional and needs `whisper.cpp` and a multilingual model.
- **Easier agent setup.** The first setup lists the agent CLIs it finds. With npm, it can install Claude Code, Codex or Gemini CLI after you confirm.
- **Settings → Extensions** lists the MCP servers, plugins, hooks and skills it finds in your CLI configuration. It never runs them.
- **Hooks for several steps.** One hook can run at several steps, and two new events cover the workers of a team.
- **Workers can send each other short notes** while they implement a ticket.
- **Errors in Logs.** The Logs tab of a ticket also shows chat and terminal errors.
- **Faster start and long diffs.** The first screen loads less code, and a long diff draws only the lines near the visible part.
- **Fixed:** on a Mac, a command to the running KanbanShift, such as opening its window, no longer fails when another one is still being answered.
- **Fixed:** after a Jira sign-in from the desktop app, the browser no longer opens KanbanShift a second time.
- **Fixed:** Browser QA waits until its browser has ended before it reports the end of a run.
- **Fixed:** when Git fails to set up a worker, KanbanShift tries once more and then tells the Lead. A workflow also resumes correctly after changes you approved.

## 0.13.3

- Find Claude Code bundled with Claude Desktop on Windows and retry discovery if a CLI update moves its executable.
- Show versioned Claude and Codex model names and keep the current CLI choices in picker order.
- Focus the confirmation button when enabling Full access so Enter confirms it.
- Wait for the process registry to record an exit before a stop returns.

## 0.13.2

- Start tickets before the first commit in a local branch or an isolated worktree.
- Choose supported earlier Claude and Codex models alongside the latest CLI offerings.
- Open project settings for Formal Verification and Evidence Verification from Start Ticket.
- Refresh the board, workspaces, and Settings with violet accents, light and dark palettes, and color-coded workflow progress.
- Import hooks and skills for review. Use trusted project skills in a running Claude Code, Codex, or Gemini CLI ticket chat.
- Match the desktop startup, loading screens, and window colors to the refreshed workspace.
- Check for updates from the status bar and receive a desktop notification for each new version.

## 0.13.1

- Start a ticket from an available base branch when the saved default is missing.
- Start Ticket highlights Implementation and read-only Code Review, and opens the live terminal by default for supported agents.
- Refresh the installed CLI's model list directly from Start Ticket after updating the CLI.
- Close ticket workspace tabs with the close button on the active tab.

## 0.13.0

- **KanbanShift Desktop** for Windows and macOS. One installer with everything inside. `npx kanban-shift` and the portable program end here: install the desktop app, and your tickets are there.
- **Work goes on when you close the window.** Workflows keep running, and terminal agents even outlive a crash or an update of KanbanShift.
- **Updates in the app.** Settings → Updates: Check, Install or Off. The status bar shows a new version with its changelog. An update waits until it interrupts no work.
- **New look.** Neutral dark and light themes, a sidebar with all tickets, a status bar, and tabs that you can split.
- **Chat and Terminal show the same process** of Claude Code or Codex, live.
- **One writer per workspace.** While a workflow writes, the chat reads. Pause it at a safe point, take over, and resume it later.
- **Files.** Explorer, search and a Monaco editor. A file that changed on disk never replaces your unsaved text.
- **Agents page and notifications** show what waits for you and what the agents did.
- **Review comments on lines.** Send all of them to the agent at once.
- **Checkpoints** before each turn that writes, and **Bring to Local** for your main checkout.
- **Git in one panel,** with the next step as its main button. Change or stop tracking a remote branch.
- **Pull requests to the end.** Edit, answer reviews, read and rerun failed checks, fix them with AI, and merge the exact commit you see.
- **Agent teams.** Implementation and Code Review each work with one agent or with a Lead and up to ten workers. Workers write in parallel in their own worktrees, and KanbanShift merges the parts. Reviewers work without seeing each other's conclusions. One agent stays the default. A team can mix Claude Code, Codex and Antigravity or Gemini CLI.
- **The chat shows the work in one line,** such as *Edited app.ts, ran 7 commands +12 −3*, which opens every call. Below it a live list has the changed files with their line counts. A file opens in Changes.
- **No Plan Review step.** The agent that writes the code also explains and plans the ticket, KanbanShift checks the plan, and you approve it. Tickets that were in Plan Review are in Plan and still wait for you.
- **Change the model in the chat.** Pick provider, model and effort under the chat input at any time. It counts from the next turn, and the conversation, plan and decisions stay.
- **Newest models only.** The pickers offer the current Claude, GPT and Gemini models that your CLI reports, never a replaced one. When Claude Code is too old for Opus 5.6 and Sonnet 5.6, KanbanShift says which update you need.
- **Fixed:** the limits of a subscription no longer get lost when they arrive before the first look at its CLI, and the Git status never misses a file that has just changed.
- **Fixed:** an idle Claude Code session no longer looks busy for good when its CLI starts slowly.
- **Fixed:** the context meter of agents and terminals counts 1M tokens for current Claude models.
- **Slash commands.** Type `/` for the commands of the chosen CLI, your project and your skills.
- **Agents panel.** Every agent of a ticket with its task, status, log, context, tokens and estimated cost.
- **Done needs a formal verification.** Z3 checks the rules of the ticket after the code review. A counterexample waits for you, and you can say why the check does not apply.
- **Pull requests with screenshots,** on GitHub with `gh` or as merge requests on GitLab with `glab`. KanbanShift walks through commit, publish, sync and push, and shows commits, reviews and CI checks on one page.
- **Long-lived Claude sign-in.** Paste the token of `claude setup-token` in Settings → Providers and stay signed in for one year.
- **Full access is the default for Implementation.** KanbanShift asks once per project. Explain, Plan and Code Review stay read-only.
- **Open a ticket in Jira** from its card and its workspace.
- **Runs on macOS** 15 or newer, on Apple silicon and Intel: agents, terminals, worktrees, tests, Browser QA and Z3. Its icon is in the menu bar and secrets are in your Keychain. The Mac app is not notarized yet.
- **No terminal window.** KanbanShift runs in the background. Right-click its icon next to the clock and choose **Stop KanbanShift**. `kanban-shift --no-browser` still runs in the terminal and shows the events.
- **Starts more than twice as fast:** about 1.5 s instead of 3.3 s.
- **See what the agent thinks.** The ticket shows its thinking, commands and file changes live, and keeps them as a log per step.
- **Every agent can do everything.** Claude Code, Codex, Antigravity CLI and Gemini CLI write code, review and run Browser QA. Antigravity CLI uses the Google sign-in of your computer.
- **Test a provider** in Settings with one short request. An expired or revoked sign-in says so within seconds and shows how to fix it.
- **Changes toolbar:** show one file or all, **Stage all**, **Stash**, **Undo all**, and open a file with your editor. Stronger colors for changes, functions and components.
- **Clearer Usage page.** Limits left first, one table of models, and failures grouped by reason. New data no longer sends you back to page 1.
- **Playwright CLI and Z3 are part of the installer.** Browser QA and formal verification need no Node.js and no download. Only a computer without Edge and Chrome downloads a browser once, by itself. When the Playwright tests of your project miss their browser, KanbanShift installs it and runs them again.
- **New demo and a 30 second video** of the real app with sample data.
- **Fixed:** the file name in a diff stays visible in a narrow window.
- **New diffs, drawn by [@pierre/diffs](https://diffs.com).** Visual Studio colors, exact words marked, and every change shown, also in whitespace. Lines between changes open where you need them.
- **Edit files in the diff.** Double-click a line or press **Edit**, then **Save** or `Ctrl+S`. If the file changed on disk meanwhile, nothing is overwritten and your text stays.
- **Skip steps when you want.** Drag a ticket to a later column or use **Skip to**. KanbanShift asks once. A ticket that skipped Testing or Code Review shows **Not verified** when it is done.
- **Claude Code sign-in matches your computer.** A gateway token in your Claude Code settings now works here too, and an expired sign-in no longer shows as signed in.
- **Jira descriptions are readable** when Jira sends them as HTML.
- **Merge into the branch you have open.** Pick a local branch, see its commits and conflicts first, then merge locally. This also shows conflicts between two tickets. You can turn local merges off per repository.
- **Resolve conflicts with AI.** KanbanShift starts the merge from the base branch and the ticket's agent edits the files. You review, stage and commit.
- **Finish or cancel a conflicted merge in the app.** Start it from the merge preview, edit and stage the files, then **Continue merge** or **Abort merge**. It is still there after a restart.
- **Quiet terminal output.** Only the address, ticket events and errors. Details stay in the log file.
- **Retry failed events** under Settings → Diagnostics, and page through all requests and errors in Usage.
- **Fixed:** updating a ticket from its base now fetches and uses the remote branch, not an old local copy.
- **Fixed:** files that still have conflict markers can no longer be staged or committed.
- **Verification tab.** It opens at the Testing step and lists every test, failed first, with expected and actual values, regressions and history. Playwright tests also get a screenshot, video and trace.
- **Failed tests lead to the right next step.** AI fixes code bugs. Environment errors show how to repair them. Outdated tests and unclear causes wait for you.
- **Changes to existing tests need your approval.** KanbanShift shows the diff before the tests run and checks it again before Done.
- **Acceptance criteria in one list** with their tests, the review result and your own check. Unchecked ones show a warning and never block Done.
- **Browser QA.** Tick the applications and test accounts, press **Run QA**, and an agent tests your running app in locked browsers. It reports bugs with steps and screenshots.
- **Settings → AI agent → Browser QA** keeps the applications of a project with their accounts and parameters. AI can find them for you, the Playwright CLI installs itself, and passwords stay in Windows Credential Manager.
- **Formal verification.** AI writes the rules of a ticket as logic, and the [Z3](https://github.com/Z3Prover/z3) solver looks for a case that breaks one. Browser QA then tries that case in the app.
- **One summary of all tests** at the top of the Verification tab.
- **Drag empty board space** to scroll sideways.
- **Fixed:** after you save a file in the diff, an older answer no longer brings the old text back.
- **Fixed:** a blocked ticket no longer offers **Retry** or **Approve** when its criteria or plan are missing.
- **Export a test report** as HTML or Markdown.
- **Settings → Storage** shows how much space evidence uses and deletes it when you choose.
- **Usage by step,** the share spent on rework per ticket, and CSV export.
- **Report file** on a test command reads JUnit XML and TRX results.

## 0.12.0

- **Full access works at once.** A new permission level counts for the running step, the later steps and the question that is open. Full access asks nothing more. The built-in denials stay.
- **Send a message at any time.** It reaches the running chat turn or workflow step at once. You no longer have to wait or stop it first.
- **Undo works everywhere.** Undo one file, a folder or everything, also staged files and also while an agent runs or a terminal is open. New files go to the Recycle Bin.
- **Diffs look like an IDE.** Side by side, with code colors, full-width red and green lines, marked words, ↑ ↓ between changes and a change count. Changed files are a tree.
- **Showing changes never blocks a file.** An agent or editor can write or delete a file while the app reads it.
- **More auto-compact sizes,** from 100K to 1M in twelve steps. The list shows which sizes are already reached.
- **Charts answer the pointer.** Point at the context bar, a trend line, the heatmap, the health bars or a donut to read the values.
- **Usage for the last 24 hours.** "By ticket" now counts exactly the selected period.
- **The Ticket tab comes before Terminal.**
- **[Interactive demo](https://dattrong0512.github.io/kanban-shift/demo.html)** in one HTML file, with sample data.

## 0.11.0

- **Only the current plan is stored.** A new plan replaces the older ones. **The first start of this version deletes older plans and their reviews from the database.** The ticket shows one line per step under **Activity**.
- **Explain's questions moved to the right.** They wait in the Plan tab with **Move to Plan**, and the chat keeps one line.
- **Auto-compact at.** Pick the context size (100K to 1M) at which a chat summarizes its older messages. The popover shows how full the context is.
- **Correct context size for Claude.** It used to add up every request of a turn.
- **A calmer board.** Each step has its own color. A card shows one short status and the agent, never raw error text. One click previews a ticket on the right, and a double-click opens its workspace.
- **Discard changes** for one file or all files, after a confirmation. New files go to the Recycle Bin.
- **Branches, amend and stashes in Git Changes.** Filter, switch or create a branch, amend the last commit, and stash or apply changes. The top picker shows the worktree name.
- **Files with only line-ending differences are no longer listed as changed.** A clicked file always shows its diff or the reason there is none.
- **Git lock fixes.** Closing the browser no longer stops Git in the middle of a write. Stage and unstage retry while Git is busy, and a stale `index.lock` can be removed with one click.
- **Model health shows dates and times** for the selected range.

## 0.10.0

- Ask follow-up questions during planning without granting write access. Answer & implement starts one implementation after the revised plan passes review.
- Answer with yes/no, single or multiple choices, a dropdown or text. Click a plan paragraph to edit at that position.
- Compare ticket requirements across versions and see code changes in the current checkout. Jira updates can notify you or trigger a reviewed implementation.
- Switch between Main and worktrees in Git Changes. Stage, commit, track, fetch, pull, push, sync, quick merge and remove a worktree without a pull request.
- Detect CLI account changes and refresh model choices. Usage shows ticket keys, estimated API costs and model health. Inspect context usage and compact on the next message.

## 0.9.1

- **Faster ticket start.** The worktree is checked out in parallel, and the setup preview runs its checks at the same time.
- **Faster ticket workspace.** The screens load before the first click, and the chat appears without waiting for the other panes.
- **Faster Changes.** Only the rows near the screen are drawn, and long files get their colors in the background. One Git comparison replaces two.
- **Faster Jira import.** Up to four tickets are fetched at once, and a cancelled import keeps the tickets it already stored.
- **Smoother terminal without a GPU.** The terminal uses the DOM renderer when WebGL would be drawn by the CPU.
- **The board says when tickets fail to load** and offers **Try again**. It used to look empty.
- **Diff fixes.** A very long file with a few edits is no longer shown as rewritten, and a file with only whitespace changes says so.
- **A picked model or permission mode survives a page reload** right after the choice, and a failed save shows an error.
- **A step that just started always shows the request behind it.**
- **The default base is always a branch,** even when a tag has the same name.
- **Unused code removed,** including API routes that no screen called.

## 0.9.0

- **You approve the plan.** A ticket stops after Plan Review until you approve the plan or request changes. Turn it off per project with **Require plan approval**.
- **The plan has its own pane.** The ticket workspace has Plan, Changes, Terminal, and Ticket tabs, and opens the one the current step needs. Drag the pane borders to resize.
- **Actions stay in view.** Permission requests, the running step with **Stop**, and every blocked step with its reason sit above the chat box.
- **Switching agent asks first.** Going from Claude to Codex stops the current session and carries a summary over. Going back resumes the earlier conversation.
- **Messages are never re-sent to another provider on their own.** On a usage limit the chat shows the reason and offers the switch.
- **Chat fixes.** Changing agent or mode no longer fails with "already has an active agent session". Scope requests, step results, and errors stay in the chat after a reload.
- **Answer Explain's questions** before moving to Plan.
- **Larger, consistent text.** Six text sizes replace over 1,200 hard-coded ones.
- **Git and setup fixes.** Actions that cannot work are hidden, nested repositories no longer count as changed files, and starting a ticket uses one dialog.

## 0.8.1

- **Top-right Update & Restart (`TopBar`, `WorkspaceNavbar`, Command Palette):** added one-click self-update with verified GitHub Release `SHA256SUMS.txt` download, Windows Job Object breakaway handoff, and atomic executable replacement.
- **Complete 11-feature Git lifecycle (P0 + P1):** added read-only pre-merge **Conflict Detection** (`git merge-tree --write-tree`), post-merge **Cleanup** (worktree removal + safe `git branch -d`), **Sync** from base branch (`merge`/`rebase` with conflict auto-abort), and safe **Revert** of recent commits (`git revert --no-edit` with conflict auto-abort) inside `MergeBranchDialog` and `RightSidebarGitCard`.
- **Auto-switch model/provider on error:** added bounded automatic fallback for both workflow steps and Ticket Chat — trying same-provider fallback models first and then cross-provider fallback across ready signed-in providers with zero silent API billing.
- **Full-size Terminal promotion & Vietnamese font/UTF-8 fixes:** clicking `Terminal` in the Right Sidebar now promotes directly to a spacious Center-Right pane (preventing `93x154` sidebar squeeze) with transient-fit guards, PowerShell UTF-8 (`chcp 65001` + `PYTHONUTF8=1`), full `unicode-range` Inter & JetBrains Mono italic subsets, and xterm WebGL `document.fonts.ready` atlas refresh.
- **Compact Worktree / Branch quick-start modal, Chat & Memory polish, and lazy workspace bundle:** dragging Backlog tickets to Explain (or clicking `Start ticket`) opens a compact Worktree / Local branch quick-start modal pre-filled with saved project defaults; hardened Chat multi-session history & deduplication (IME `isComposing`, queue delivery/cancel, race guards); simplified Memory to auto-active entries without a Verify queue (every assistant reply auto-saved as active, Add & Delete UI only); and lazy-loaded `TicketWorkspaceOverlay` (reducing initial `index-*.js` to ~521 KiB).

## 0.8.0

- **Native Windows system tray icon & right-click Exit:** added a zero-dependency Win32 notification-area icon (`Open KanbanShift` on double-click or context menu, `Exit` to stop the local server cleanly, automatic restoration after Explorer restarts, and clean removal on shutdown) plus a multi-resolution branded Windows executable and tray icon (`16x16`, `32x32`, `48x48`, `256x256`).
- **Vibe-Kanban 4-zone pure-white light workspace defaulting to multi-file syntax-highlighted Code Changes:** redesigned `TicketWorkspaceOverlay` as a full-viewport (`fixed inset-0`) 4-zone workspace with a slim `36px` `WorkspaceNavbar` (direct Light/Dark theme toggle, contextual Split/Unified & Collapse/Expand All diff controls, 4 pane toggles, `Ctrl+Shift+B/C/I` shortcuts), collapsible `260px` `WorkspaceLeftSidebar`, Center-Left Claude Chat, Center-Right defaulting to lazy-loaded `MultiFileDiffFeed` (`highlight.js/lib/core` with 16 core languages emitting D12 CSP-safe `.hljs-*` spans, word-level diffs, sticky headers, progressive mount, ref-only `useScrollSync`), and collapsible `300px` `WorkspaceRightSidebar` (`Changes` folder-first `FileTree`, `Git` Repo + Working Branch cards, strictly per-ticket `Terminal` accordion, and `Ticket` details accordion).
- **Forced `kanbanshift.theme.v2` pure-white light migration & 3-surface tokens:** migrated theme storage to `kanbanshift.theme.v2` (ignoring legacy `kanbanshift.theme='dark'` and booting via `initTheme()` without stamping default `'light'` into `localStorage`) with crisp 3-surface pure-white light tokens (`#FFFFFF` / `#F3F3F1` / `#FFFFFF`, `#4B4FC0` Soft Indigo accent), neutral engineering dark mode, and GitHub Light/Dark CSP-safe `.hljs-*` and diff tokens.
- **Per-ticket lock-free PowerShell Workspace Shell ConPTY & `⤢` expand:** added `kind: "shell"` ConPTY terminals launching allowlisted `pwsh.exe` / Windows PowerShell (`-NoLogo`) inside the ticket workspace without acquiring workspace writer leases, consuming agent slots, or leaking MCP tokens, strictly isolated per ticket inside Right Sidebar `Terminal` (zero `Activity`/`Logs`/cross-ticket leakage) with seamless `⤢` promotion into Center-Right and opt-in `Open in CLI` for agent CLIs.
- **Hybrid Virtualized Claude Chat, 2-tier Composer & queue cancel API:** upgraded `ChatStream` with hybrid virtualization, typed tool action classification (`actionType` + file/command metadata), inline queued follow-up banners with `DELETE /api/sessions/{id}/queue/{messageId}` cancellation, and a unified 2-tier bordered `ChatComposer` card.
- **Batched `git cat-file --batch` changes API & worktree `gitDir` watcher:** added `GET /api/tickets/{id}/workflow/git/changes` and `GET /api/projects/{id}/git/changes` backed by batched `git cat-file --batch` blob streaming with byte budgets and incremental `?paths=...` refresh, plus worktree `.git` `gitDir` watching and ticket-scoped `GitChanged` events.
- **Sign-in and activity loop fixes:** hardened `WorkflowAuthRetry`, `ClaudeCodeAgent` stderr diagnostics, `ProviderService` auth probing, and session event normalization to eliminate auth-expired retry loops and surface actionable diagnostics.

## 0.7.0

- **Claude-style pure-white default theme & Inter typography:** switched the default theme (`:root`) to clean white (`#FFFFFF` canvas, `#F9F8F6` surfaces, `#1A1918` ink) with self-hosted Inter and JetBrains Mono fonts while keeping Warm Charcoal dark mode and System theme support.
- **Vibe-Kanban split Ticket Workspace & rebuilt Claude-style Chat:** clicking any ticket opens a near-fullscreen focused workspace (`Chat | Changes / Terminal / Both | Info`) with instant interactive terminal launch (no blocking launch modal), live incremental diff stats, borderless Markdown prose, collapsible tool and reasoning rows, rounded pill composer with `ModelEffortPopover` and `PermissionModePopover`, mid-session `PATCH /api/sessions/{id}/settings`, and two-way terminal/chat handoff.
- **Hardened manual Explain gate & ergonomic leases:** enforced D16 Explain-first gating across start, Jira requirement updates, rework, and hand-back flows; prevented read-only steps from falsely waiting on open terminals and released standalone write-chat workspace leases immediately when idle.
- **Compact Session Statistics popover:** wired `SessionStatsTrigger` into both the Chat composer and `TerminalInfoStrip` (`compact` mode) with live `/api/sessions/{id}/stats` and `/api/tickets/{id}/stats` metrics, throughput/cache dual-series sparkline, speed, TTFT, and subagent/workflow step totals.
- **Powertools-style Usage & Quota dashboard:** added SQLite `usage_turns` and `usage_log_checkpoints` indexing, versioned API-equivalent pricing, 4-tab `Usage` view (`Overview`, `Requests`, `Errors`, `Quota`) with activity heatmap and model health bars, and on-demand provider quota refresh (`POST /api/providers/{kind}/quota/refresh`).
- **De-duplicated Board & Settings chrome:** hid the Board bottom dock into a floating running-terminals pill when no workspace is open, consolidated Git delivery in `ChangesPanel` and permissions in Settings (`DeliveryPanel` and `PermissionSettings` removed), removed column overflow menus and the duplicate Board toolbar Model button, and tucked `ProjectJsonEditor` behind an `Edit JSON` toggle.

## 0.6.0

- Open a ticket workspace with live activity, terminal, and changes.
- Review Explain before moving to Plan.
- See reported token usage in the terminal footer.

## 0.5.2 — 2026-12-21

- Stream readable Explain output in the ticket and dock. Start work from Jira descriptions and linked issues when no acceptance criteria are provided.
- Reuse project setup for new tickets and configure optional models beside Filter.
- Format Jira comment JSON and provide links to images and attachments.
- Run read-only Explain while another ticket's terminal edits the same workspace.

## 0.5.1 — 2026-12-21

### Added

- Create a Windows desktop shortcut on the first interactive launch.
- Add an offline, interactive guide to the ticket workflow and local architecture.

### Changed

- Rename the source directories to `backend/` and `frontend/`. Group backend tests by module and give frontend features ownership of their API clients.
- Share session-log discovery and private-file handling. Embed the published repository manifest schema directly in the executable.
- Extract terminal output buffering, manifest Markdown parsing, provider model parsing, and file-diff requests from their coordinators.

### Fixed

- Preserve terminal input modes when replaying truncated output. Keep Changes, Board, and Filter usable when the terminal dock is open on compact windows.
- Refresh open file diffs after edits even when the Git status letter stays the same.
- Preserve transcript continuity when a conversation resumes. Clean up only Jira credentials owned by the current database.
- Keep workflow results readable across retries and organize agent sign-in guidance in Settings.

## 0.5.0

- Added the terminal dock with durable session metadata, model and effort controls, and quota status.
- Added project memory and redacted conversation search.
- Improved Git diff, worktree watching, browser performance, and workflow recovery.

## 0.4.2 — 2026-12-18

- Warm Charcoal default dark theme.
- Improved terminal controls, clipboard, ConPTY, and SignalR.
- Versioned model selection and flexible workspace setup.
- Automatic terminal launch and Jira title recovery.

## 0.4.1 — 2026-12-18

- Ticket Setup Modal before work starts.
- Simplified ticket Overview and docked Logs.
- Improved drag-and-drop and branch naming.
- Automatic Jira and provider authentication refresh.
- Improved Jira issue parsing and release tests.

## 0.4.0 — 2026-12-18

- Redesigned workspace with an interactive terminal dock.
- Live agent activity and context usage.
- Parallel agents and broadcast input.
- Usage dashboard and quota tracking.
- Git staging, commit, merge, and diff management.
- Permission rules, MCP catalog, model selection, and sign-in recovery.

## 0.3.0 — 2026-12-18

- Automatic CLI detection and refresh.
- Trust-preserving configuration export.
- Improved skills, hooks, and permission validation.
- Responsive settings and live JSON synchronization.
- Remote-aware Git publishing and improved npm installation.

## 0.2.0 — 2026-12-17

- Two-step onboarding and environment setup.
- Jira board integration and link-based import.
- Unified AI agent settings.
- Repository configuration through `.kanbanshift/`.
- Global skills and hooks.
- Live JSON editors.

## 0.1.0 — 2026-12-17

- Kanban workflow with review and verification gates.
- Claude Code, Codex, and Gemini CLI integration.
- Agent permissions, approval modes, and concurrency controls.
- Read-only Jira and Confluence integration via MCP.
- Git worktrees, branches, and user-controlled delivery.
- Project memory, skills, hooks, and automation.
- Ticket Watcher and requirement version history.
- Local SQLite storage.
- Single Windows x64 executable and npm launcher.
- Accessible light and dark themes.

## 0.1.0-rc.1 — 2026-12-15

- First pre-release with workflow, agents, Git, Jira, and single-file packaging.
