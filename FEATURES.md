# Features

KanbanShift feature history and roadmap.

## v0.11.0

- One stored plan per ticket, a short Activity timeline, and Explain's questions next to the plan.
- A chosen context size at which chats compact themselves.
- Color-coded board columns and calmer cards. One click previews, a double-click opens the workspace.
- Git Changes with discard, branch filter, new branch, amend, stashes and stale lock recovery.
- Dates and times on the model health chart.

## v0.10.0

- Read-only plan discussions, structured answers and click-to-edit plans.
- Manual Jira notifications or automatic code changes after review.
- Git Changes with checkout selection, upstream tracking, sync and quick merge.
- CLI sign-in detection, model health, API cost estimates and context controls.

## v0.9.1

- Faster ticket start, ticket workspace, Changes, and Jira import.
- Smoother terminal on machines without GPU acceleration.
- A clear message with **Try again** when tickets fail to load.

## v0.9.0

- Plan approval by the user after Plan Review, with a per-project setting.
- Plan, Changes, Terminal, and Ticket tabs with resizable panes.
- Permission requests, Stop, and blocked steps always visible above the chat box.
- Agent switching that asks first, carries a summary over, and resumes the earlier conversation on return.
- Six consistent text sizes across the app.

## v0.8.1

- Top-right **Update & Restart** button (`TopBar`, `WorkspaceNavbar`, Command Palette) with verified GitHub Release `SHA256SUMS.txt` download, Windows Job Object breakaway handoff, and atomic executable replacement.
- Complete 11-feature Git lifecycle inside `MergeBranchDialog` and `RightSidebarGitCard`: read-only pre-merge Conflict Detection (`git merge-tree --write-tree`), post-merge Cleanup (worktree + safe `git branch -d`), Sync from base branch (`merge`/`rebase` with conflict auto-abort), and safe Revert of recent commits (`git revert --no-edit` with conflict auto-abort).
- Auto-switch model/provider fallback on error across workflow steps and Ticket Chat (same-provider models first, then ready signed-in cross-provider fallback, bounded retry cap, zero silent API billing).
- One-click full-size Terminal promotion into Center-Right with transient-fit guards, PowerShell UTF-8 (`chcp 65001` + `PYTHONUTF8=1`), full Vietnamese `unicode-range` Inter & JetBrains Mono italic subsets, and xterm WebGL `document.fonts.ready` atlas refresh.
- Compact Worktree / Local branch quick-start modal for Backlog tickets, hardened Chat multi-session history & deduplication (IME `isComposing`, queue delivery/cancel, race guards), auto-active Memory without a Verify queue (Add & Delete only), and lazy-loaded `TicketWorkspaceOverlay` (~521 KiB initial `index-*.js`).

## v0.8.0

- Native Windows system tray icon with double-click / right-click `Open KanbanShift`, right-click `Exit`, Explorer restart recovery, zero-dependency Win32 integration, and multi-resolution branded executable/tray icon.
- Full-viewport 4-zone `vibe-kanban` Ticket Workspace (`WorkspaceNavbar`, `WorkspaceLeftSidebar`, Center-Left Claude Chat, Center-Right Code Changes default, `WorkspaceRightSidebar` with `Changes` / `Git` / `Terminal` / `Ticket` accordions).
- Lazy-loaded multi-file syntax-highlighted diff feed (`MultiFileDiffFeed` + `highlight.js/lib/core` 16 core languages, D12 CSP-safe `.hljs-*` spans, word-level diffs, sticky headers) paired with folder-first `FileTree` and ref-only `useScrollSync`.
- Forced `kanbanshift.theme.v2` pure-white light migration (`initTheme()`, 3-surface `#FFFFFF` / `#F3F3F1` / `#FFFFFF` tokens, `#4B4FC0` Soft Indigo accent, neutral engineering dark mode, direct navbar Light/Dark toggle).
- Per-ticket lock-free PowerShell Workspace Shell ConPTY (`kind: "shell"`) inside Right Sidebar `Terminal` with `⤢` Center-Right promotion, zero `Activity`/`Logs`/cross-ticket leakage, and opt-in `Open in CLI` for agent CLIs.
- Hybrid virtualized Claude Chat stream with typed tool action classification, unified 2-tier Composer card, and queued follow-up cancellation API.
- Batched `git cat-file --batch` workspace changes API with incremental `?paths=...` refresh, worktree `gitDir` watcher, and ticket-scoped `GitChanged` events.
- SHOP-1052 OAuth/auth-expired loop fixes, stderr diagnostics, and session event normalization improvements.

## v0.7.0

- Claude-style pure-white light default theme and Inter + JetBrains Mono typography.
- Vibe-Kanban split Ticket Workspace (`Chat | Changes / Terminal / Both | Info`) with instant interactive terminals and live diff counts.
- Rebuilt Claude-style Ticket Chat with `ModelEffortPopover`, `PermissionModePopover`, reasoning rows, mid-session settings updates, and two-way terminal/chat handoff.
- Hardened D16 manual Explain gate and improved terminal/chat workspace lease ergonomics.
- Compact Session Statistics popover in Chat and `TerminalInfoStrip` with throughput/cache sparklines.
- Powertools-style Usage & Quota dashboard backed by SQLite `usage_turns` and on-demand provider quota refresh.
- De-duplicated Board, ticket panel, and Settings chrome.

## v0.6.0

- Open a ticket workspace with live activity, terminal, and changes.
- Review Explain before moving to Plan.
- See reported token usage in the terminal footer.

## v0.5.2 — 2026-12-21

- Live Explain, project setup defaults, and per-ticket model overrides.
- Jira linked context, readable JSON comments, and image links.

## v0.5.1 — 2026-12-21

- Improved terminal recovery, resume, and workspace switching.
- Improved terminal input, clipboard, tabs, sizing, and accessibility.
- Faster Board startup and Git metadata retrieval.
- Improved Changes layout, diff refresh, and file handling.
- Improved provider authentication and Gemini model discovery.
- Improved conversation management and transcript recovery.
- Improved diagnostics, credential cleanup, and temporary file cleanup.
- Added a Windows desktop shortcut and [interactive guide](https://dattrong0512.github.io/kanban-shift/guide.html).

## v0.5.0 — 2026-12-18

- WebGL terminal rendering and optimized streaming.
- Persistent terminal sessions, resume, and sign-in recovery.
- Redesigned Terminal Dock with model, quota, and session controls.
- Dedicated Memory view with searchable knowledge and conversations.
- Faster Git operations, worktree watching, and virtualized diffs.
- Dynamic model and reasoning-effort discovery.
- Smaller initial bundle, isolated rendering, and performance benchmarks.
- Workflow reliability fixes.

## v0.4.2 — 2026-12-18

- Warm Charcoal default dark theme.
- Improved terminal controls, clipboard, ConPTY, and SignalR.
- Versioned model selection and flexible workspace setup.
- Automatic terminal launch and Jira title recovery.

## v0.4.1 — 2026-12-18

- Ticket Setup Modal before work starts.
- Simplified ticket Overview and docked Logs.
- Improved drag-and-drop and branch naming.
- Automatic Jira and provider authentication refresh.
- Improved Jira issue parsing and release tests.

## v0.4.0 — 2026-12-18

- Redesigned workspace with an interactive terminal dock.
- Live agent activity and context usage.
- Parallel agents and broadcast input.
- Usage dashboard and quota tracking.
- Git staging, commit, merge, and diff management.
- Permission rules, MCP catalog, model selection, and sign-in recovery.

## v0.3.0 — 2026-12-18

- Automatic CLI detection and refresh.
- Trust-preserving configuration export.
- Improved skills, hooks, and permission validation.
- Responsive settings and live JSON synchronization.
- Remote-aware Git publishing and improved npm installation.

## v0.2.0 — 2026-12-17

- Two-step onboarding and environment setup.
- Jira board integration and link-based import.
- Unified AI agent settings.
- Repository configuration through `.kanbanshift/`.
- Global skills and hooks.
- Live JSON editors.

## v0.1.0 — 2026-12-17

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

## v0.1.0-rc.1 — 2026-12-15

- First pre-release with workflow, agents, Git, Jira, and single-file packaging.

## Roadmap

- [ ] Import skills from Git repositories.
- [ ] Show a badge for tickets reopened by Jira changes.
- [ ] Linux, macOS, and Windows ARM64 support (deferred).
