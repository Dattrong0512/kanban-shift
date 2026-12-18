# Features

KanbanShift feature history and upcoming work.

Legend: `[x]` shipped · `[ ]` planned.

## Releases

| Release | Date | Highlights |
| --- | --- | --- |
| `v0.3.0` | 2026-12-18 | Automatic CLI detection on first load with reliable Refresh, trust-preserving `.kanbanshift/` export, clean skill bodies with step and provider arrays, specific validation errors and D15 allow-rule checks, a Board-only right panel, inline form feedback with live JSON sync, remote-aware Publish, and an npm download progress bar. |
| `v0.2.0` | 2026-12-17 | Two-step onboarding wizard with inline provider and Jira setup, workspace setup notice, Jira board-source views and link resolver, unified AI agent settings with effective-config preview, `.kanbanshift/` repository manifests and export, Global defaults with usage tracking, live JSON settings editors with bundled font fixes, and unified `.artifacts/` build hygiene. |
| `v0.1.0` | 2026-12-17 | Full 7-step Kanban workflow, Claude Code, Codex, and Gemini CLI (ACP) support with three approval levels, read-only Jira/Confluence MCP integration, Git worktrees and delivery tracking, project memory, Ticket Watcher, automation rules, Warm Paper UI, single-file `kanban-shift.exe`, and `npx kanban-shift` launcher. |
| `v0.1.0-rc.1` | 2026-12-15 | First pre-release candidate covering the core workflow, Git delivery, Jira MCP import, Claude Code and Codex sessions, and single-file packaging. |

## Planned

- [ ] **Import skills from a Git repository**: browse and import reviewed `SKILL.md` snapshots directly from a Git URL.
- [ ] **Dedicated "Reopened by Jira change" badge**: distinguish Done tickets reopened by a Jira requirement update from other requirement changes (currently shown as "Requirement changed").
- [ ] **Additional platforms**: Linux, macOS, and Windows ARM64 are deferred while the app focuses on Windows x64 ([D2](docs/decisions.md#d2-windows-x64-only)).

## Unreleased

<!-- New PRs add user-visible entries here as `- [x] ...` (or `- [ ] ...` for partial work). -->

- [x] **Automatic retry after a false "sign-in expired"**: when a step fails with an expired sign-in but the CLI still reports a subscription sign-in, the step is retried automatically (at most twice); you are asked to sign in only when the sign-in is really gone ([D5](docs/decisions.md#d5-subscription-authentication-and-safeguards)).
- [x] **Wider Chat and Changes**: the Board view has `Board · Chat · Changes` tabs at the top so chat and diffs use the full width; the right panel keeps the ticket's `Overview` and a new `Logs` tab (step results plus every agent session's tool calls, approvals and errors).
- [x] **Smooth card dragging**: the dragged card follows the pointer above all columns instead of being clipped by its column.
- [x] **Simpler Start**: choose the agent and start; workspace options (worktree or branch, base branch, reuse) are folded into `Workspace options`.
- [x] **One place per setting**: the Atlassian connection and its read-only permission list live only in Settings → Jira; the project's requirement rules live only in the Jira view (the Jira project is picked in Board source); verification commands live only in Settings → AI agent → Verification.
- [x] **Steadier layout**: the page itself no longer scrolls away leaving a blank area, the Settings section list stays in one place, and the KanbanShift logo returns to the board.
- [x] **Model and reasoning-effort pickers**: choose each agent's model and reasoning effort from what the CLI reports when starting a ticket (separately for Code and Review agents) or starting a chat session, wired to Claude Code `--effort` and Codex turn `effort`.
- [x] **New worktrees next to the project**: new ticket worktrees live in `<parent>\<repo>.worktrees\<TICKET-ID>` beside your repository while earlier tickets keep their existing worktree under app data, and Start shows the default base branch as a faded `(recommended)` placeholder ([D29](docs/decisions.md#d29-windows-paths-branch-slugs-and-onedrive-warnings)).
- [x] **Shell refresh and interactive terminal dock**: adds a fixed `64px` icon rail (`Board`, `Jira`, `Usage`, `Settings`), a `Board · Changes` toolbar with search and filters, 8 accented workflow columns, and a resizable bottom terminal dock backed by native Windows ConPTY (`Open terminal`, `Open in terminal` for workflow and read-only review sessions, and `Hand back to workflow`) ([D3](docs/decisions.md#d3-uiux-and-visual-identity), [D33](docs/decisions.md#d33-interactive-terminal-sessions)).
- [x] **Live agent cards on the board**: tails Claude Code and Codex terminal JSONL logs alongside structured sessions to show a live running spinner, 2-line activity preview, dual code/review agent footer, context-usage meter (highlighting >70%), `Needs you` highlight, and `Terminal open · workflow paused` state on board cards.
- [x] **Parallel agent limits and terminal broadcast input**: configures live global (`Agents at once`, default 3) and per-subscription (`Per subscription`, 1–5 default 3) concurrency limits across both structured sessions and interactive terminals in Settings → Providers, and adds `Ctrl+click` tab grouping with a Broadcast toggle in the terminal dock to send typed input to every grouped terminal ([D5](docs/decisions.md#d5-subscription-authentication-and-safeguards), [D17](docs/decisions.md#d17-concurrency-and-workspace-locking)).
- [x] **Usage dashboard**: adds a `Usage` view in the left rail (`GET /api/usage`) combining structured sessions and deduplicated terminal JSONL logs into 4 summary tiles (tokens today, 7-day trend, Claude-reported cost, live running/waiting agents), a stacked daily bar chart (`7d`/`14d`/`30d`), cached subscription quota meters, and a clickable per-ticket breakdown.

## v0.3.0

- [x] **Automatic provider CLI detection on startup and first load**: detects Claude Code, Codex, and Gemini CLI automatically on a fresh data directory with coalesced single-flight probes and shared `ProviderLocator` resolution across Settings and onboarding environment checks ([D4](docs/decisions.md#d4-official-agent-cli-integration-over-structured-stdio)).
- [x] **Trust-preserving semantic repository manifest export and round-trip**: compares `.kanbanshift/` skills, hooks, verification commands, permission rules, and MCP tools semantically before writing, round-trips skill Markdown byte-identically, and re-pins trusted repository hashes on export writes so exporting never revokes your own trust ([D32](docs/decisions.md#d32-repository-configuration-manifests-and-global-default-trust-rules)).
- [x] **Clean skill instruction bodies and array scope metadata**: strips YAML front matter from stored and served skill bodies (including `kanbanshift_get_skill`) while preserving raw file provenance hashes, and exposes `steps` and `providers` arrays across automation, global defaults, and preview APIs ([D24](docs/decisions.md#d24-two-channel-context-injection-without-workspace-files)).
- [x] **Specific agent configuration and D15 permission validation errors**: returns distinct machine codes and specific error messages per failed skill, hook, or MCP validation rule (naming rejected hook commands and listing allowed inline commands), and rejects ineffective `allow` permission rules that are always denied by KanbanShift's built-in D15 safety policy ([D15](docs/decisions.md#d15-two-layer-agent-permission-policy-and-approval-modes), [D25](docs/decisions.md#d25-provider-agnostic-hook-engine)).
- [x] **Board-scoped right panel and responsive AI agent settings layout**: starts the right ticket panel collapsed on first launch with `localStorage` persistence, auto-opens it on ticket selection, hides it on Jira and Settings so Settings uses the full width, and stacks live JSON editors cleanly below AI agent forms at `1280px` viewports ([D3](docs/decisions.md#d3-uiux-and-visual-identity)).
- [x] **Inline form validation feedback, live JSON editor sync, and canonical agent labels**: renders save status and validation alerts directly next to the submitted form button with automatic focus, refreshes project JSON editors immediately after every form or repository-suggestion mutation, formats step and provider scopes in workflow order across forms, item rows, dialogs, and Overview, excludes disconnected Jira MCP tools from available counts with an `Unavailable` badge, and clarifies D15 permission rule precedence.
- [x] **Consistent provider Checking state, empty-Backlog Connect Jira shortcut, and remote-aware Git publish**: displays `Checking…` across Onboarding, the workspace setup notice, and Settings → Providers while detection is in flight, adds a `Connect Jira` action to an empty Backlog when Jira is disconnected, disables `Publish` with an inline hint when a Git repository has no remote (`hasRemote: false`), and renders backtick-wrapped commands in errors as `<code>` elements ([D26](docs/decisions.md#d26-done-means-verified-git-delivery-is-always-user-initiated)).
- [x] **Reliable provider Refresh and detection errors**: Refresh finds a CLI installed after it was first reported missing, Claude Code and Codex are probed in parallel, and a failed probe shows its reason on the card instead of failing the providers list.
- [x] **Clearer npm first run**: a one-line download progress bar, the folder the exe is kept in, `Verifying` and `Starting` steps after the download, and a hint for `npx kanban-shift @latest` typed with a space.

## v0.2.0

- [x] **Onboarding environment checks for all CLIs and PowerShell long-paths fix**: detects Claude Code, Codex, and Gemini CLI with per-provider install hints and provides a copy-pasteable elevated PowerShell command when Windows long paths are disabled ([D29](docs/decisions.md#d29-windows-paths-branch-slugs-and-onedrive-warnings)).
- [x] **Workspace setup notice**: displays a dismissible Warm Paper setup bar at the top of the workspace when no agent CLI is ready or Jira is disconnected, with quick links to Settings → Providers and Settings → Jira and automatic live dismissal once setup completes.
- [x] **Two-step onboarding wizard with inline tool setup**: adds repositories directly from the folder picker into an optional Connect your tools step with inline Agent CLI and Atlassian Jira accordions, live readiness badges, and one-click copy buttons for environment install and fix commands.
- [x] **Self-hosted font weight fixes and Project Settings live JSON editor**: bundles all required IBM Plex Sans, Source Serif 4, and JetBrains Mono weights with emitted CSS font variables, aligns the Permissions rule form, and adds a side-by-side live JSON preview and direct editor for Verification, Permissions, Memory, and Automation settings.
- [x] **Jira board source views and link resolver**: pick a Jira project from a searchable list (with automatic fallback to key entry) or paste a Jira board/issue link to preview and import from Active sprint, Backlog, or Open issues views, with a collapsed Advanced JQL search disclosure and an empty Backlog shortcut to load tickets from Jira ([docs](docs/jira.md)).
- [x] **Unified AI agent settings & effective-config Overview**: replaces project sub-sections with **Overview**, **Skills**, **Hooks**, **Tools & permissions** (including per-project approval defaults), **Verification**, and **Memory** tabs, with a step/provider effective-config preview and skill catalog budget meter ([docs](docs/automation.md)).
- [x] **Repository configuration manifests & export (`.kanbanshift/`)**: reviews and trusts skills, hooks, verification commands, permission rules, and MCP read tools from the project repository root with SHA-256 hash revocation, JSON Schema validation ([schema](docs/schema/kanbanshift.schema.json)), and diff-previewed export without auto-committing ([D32](docs/decisions.md#d32-repository-configuration-manifests-and-global-default-trust-rules)).
- [x] **Global agent defaults with usage tracking, copy, and promote**: manages global skills and hooks under **Settings → Global defaults** with per-project usage and override counts, plus untrusted copy-to-project and promote-to-global actions ([docs](docs/automation.md)).

## v0.1.0

### Board & workflow
- [x] **7-step Kanban pipeline**: Backlog → Explain → Plan → Plan Review → Implement → Testing → Code Review → Done, advancing automatically through review and verification gates and pausing when human input is needed.
- [x] **Review and verification gates**: required user-approved verification commands and structured Plan/Code Review gates must pass on the exact current workspace fingerprint before Done ([D10](docs/decisions.md#d10-verification-testing), [D11](docs/decisions.md#d11-structured-review-output-and-approval-gates)).
- [x] **Structured review dialogue**: tracks stable finding IDs (`F-n`), producer responses, reviewer re-checks, and user review questions without burning retry budgets.
- [x] **Plan artifacts and editor**: stores versioned, immutable approved plans in SQLite with inline editing, acceptance criteria mapping, and optional manual export to the repository ([D16](docs/decisions.md#d16-explain-and-plan-as-sqlite-artifacts)).
- [x] **Clear waiting reasons and durable queue**: queues excess sessions and verification runs in SQLite with "Run next" and explicit waiting badges for verification slot, busy workspace, subscription limit, or agent slot ([D17](docs/decisions.md#d17-concurrency-and-workspace-locking)).
- [x] **Delta resume on reruns**: compatible reruns within the same revision continue the prior agent session and send only the brief sections that changed ([D24](docs/decisions.md#d24-two-channel-context-injection-without-workspace-files)).
- [x] **Manual edit detection**: workspace edits outside an active agent run invalidate stale test and review results, pause at Testing for confirmation, and restore prior evidence if reverted ([D7](docs/decisions.md#d7-manual-user-edits)).
- [x] **Keyboard and drag-and-drop board control**: drag cards through the workflow engine or use `J`/`K`, `Enter`, and the `"Move to…"` menu.

### Agents
- [x] **Claude Code, Codex, and Gemini CLI (ACP)**: supports Ask, Write, and full workflow steps across Claude Code, Codex, and Gemini CLI `0.74.0+` over `--acp`, with legacy Gemini CLI builds falling back safely to Read only ([docs](docs/cli-compatibility.md)).
- [x] **Ticket streaming chat**: live token streaming, collapsible tool calls, ANSI output, safe Markdown rendering, scroll-position memory, and three explicit composer modes — Ask, Change code, and Change scope ([D8](docs/decisions.md#d8-explicit-chat-intent-modes)).
- [x] **Three workspace approval levels**: choose Ask every time (default), Auto-approve edits, or Full access (with a first-time per-project risk confirmation) per project or mid-session without restarting an active turn ([D15](docs/decisions.md#d15-two-layer-agent-permission-policy-and-approval-modes)).
- [x] **Two-layer Git and credential guardrails**: blocks `git commit`, `git push`, `git merge`, `git rebase`, `git reset --hard`, branch/worktree mutations, credential access, and out-of-workspace writes at both the CLI rule layer and the host permission policy ([docs](docs/cli-compatibility.md#approval-modes-and-d15-two-layer-enforcement)).
- [x] **Subscription safeguards and quota tracking**: runs your locally installed CLIs via official login commands, shows subscription quota meters, limits subscription concurrency, and stops on rate limits instead of auto-retrying or falling back to API billing ([D5](docs/decisions.md#d5-subscription-authentication-and-safeguards)).
- [x] **Isolated provider homes and environment scrubbing**: spawns agents with a strict environment allowlist and isolated homes for Codex and Gemini CLI so user-global MCP servers, hooks, or ambient API keys never leak into sessions ([D4](docs/decisions.md#d4-official-agent-cli-integration-over-structured-stdio)).
- [x] **Read-only KanbanShift MCP Proxy**: gives agents per-session bearer-authenticated read access to ticket context, plans, findings, test output, verified memory, allowlisted Jira/Confluence tools, and approved project read tools ([D14](docs/decisions.md#d14-read-only-kanbanshift-mcp-proxy-for-agents)).

### Jira
- [x] **Atlassian Remote MCP connection**: connects via OAuth 2.1 (with automatic token refresh) or an API token stored in Windows Credential Manager, with clear reconnect prompts when credentials expire ([D13](docs/decisions.md#d13-jira-and-confluence-via-atlassian-remote-mcp)).
- [x] **JQL import and read-only enforcement**: imports tickets with pagination and `evidence` views, reads linked issues, comments, and Confluence pages, and never comments on, transitions, or edits Jira.
- [x] **Acceptance criteria tracking**: extracts acceptance criteria from a configured custom field or heading with stable `AC-<n>` IDs across versions, or lets Explain propose criteria for local confirmation ([D30](docs/decisions.md#d30-deterministic-acceptance-criteria-extraction-and-stable-ids)).
- [x] **Ticket Watcher**: opt-in per-ticket polling (`Notify Only` or `Auto Update`) that classifies changes by field, debounces updates, enforces daily limits, and stops after Plan Review for explicit human approval ([D23](docs/decisions.md#d23-ticket-watcher-and-auto-update-guardrails)).

### Git
- [x] **Multi-project Git workspaces**: add, switch, and remove local Git repositories with OneDrive/Dropbox sync warnings and per-ticket worktree or local branch creation from local or remote bases ([D29](docs/decisions.md#d29-windows-paths-branch-slugs-and-onedrive-warnings)).
- [x] **Changes diff and user-controlled delivery**: inspect staged, unstaged, untracked, and base-branch diffs, pick files to commit (honoring pre-commit hooks), copy a Markdown PR summary, push without force, and safely remove worktrees ([D26](docs/decisions.md#d26-done-means-verified-git-delivery-is-always-user-initiated)).
- [x] **Live delivery status badges**: Done cards track Uncommitted, Committed, and Pushed state even when you commit or push from an external terminal.
- [x] **Fast workspace fingerprinting**: tracks workspace content via a temporary Git index copy to detect modifications across testing, review, and manual edits ([D6](docs/decisions.md#d6-workspace-content-fingerprint)).

### Project knowledge
- [x] **Verified project memory**: captures step learnings without extra LLM calls, checks for duplicates, and supports offline keyword search across English and Vietnamese (with or without diacritics) plus opt-in local Model2Vec or OpenAI-compatible hybrid search ([D22](docs/decisions.md#d22-project-memory-and-optional-local-embeddings)).
- [x] **Project skills, hooks, and MCP read tools**: review and trust project or global skills, 14-event lifecycle hooks (including repository `.kanbanshift/hooks.json` suggestions), and read-only project MCP tools before they run ([docs](docs/automation.md)).
- [x] **Ticket version history**: compares requirements, acceptance criteria, plans, and reviewed code/doc diffs across ticket versions.
- [x] **On-demand `kanbanshift_get_skill` MCP tool and skill catalog brief**: step briefs carry only a bounded skill catalog (name, version, and single-line description within 1,500 characters) and agents fetch full trusted skill bodies via `kanbanshift_get_skill`, scoped to project, provider, and workflow step ([automation](docs/automation.md), [D24](docs/decisions.md#d24-two-channel-context-injection-without-workspace-files)).

### App
- [x] **Single `kanban-shift.exe` and `npx kanban-shift` launcher**: self-contained Windows x64 binary with embedded React UI, self-hosted fonts, SQLite on disk (~77 MB idle RAM), SHA-256 verification, and CLI commands (`doctor`, `status`, `stop`, `update`, `.`) ([install](docs/release/INSTALL.md), [performance](docs/release/performance.md)).
- [x] **Warm Paper UI and accessibility**: light and dark themes with WCAG AA contrast checks, `Ctrl+K` command palette, Settings hub with Diagnostics, and full keyboard navigation ([guidelines](docs/ui-guidelines.md)).
- [x] **Local-only security and crash recovery**: loopback-only `127.0.0.1` server, single-use auth cookie, single-instance lock, Windows Job Objects for zero orphan child processes, and safe crash recovery ([security](SECURITY.md), [D9](docs/decisions.md#d9-process-management-and-crash-recovery)).
