# Features

KanbanShift feature history and roadmap.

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
