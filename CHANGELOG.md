# Changelog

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
