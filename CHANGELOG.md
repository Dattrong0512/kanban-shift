# Changelog

## 0.7.1

- **Native Windows system tray icon & right-click Exit:** added a zero-dependency Win32 notification-area icon (`Open KanbanShift` on double-click or context menu, `Exit` to stop the local server cleanly, automatic restoration after Explorer restarts, and clean removal on shutdown).
- **Branded Windows application icon:** embedded a clean-room multi-resolution KanbanShift icon (`16x16`, `32x32`, `48x48`, `256x256`) into `kanban-shift.exe` for Explorer, shortcuts, and the system tray.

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
