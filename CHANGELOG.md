# Changelog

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
- **SHOP-1052 OAuth/auth-expired & activity loop reliability fixes:** hardened `WorkflowAuthRetry`, `ClaudeCodeAgent` stderr diagnostics, `ProviderService` auth probing, and session event normalization to eliminate auth-expired retry loops and surface actionable diagnostics.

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

See the [feature history](FEATURES.md) for details on this and earlier releases.
