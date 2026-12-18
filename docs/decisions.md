# Architecture and Design Decisions

Code comments formatted as `Dn` (for example `(D15)` or `D23 guardrail`) refer to the numbered decisions in this file. When code comments or other docs conflict with this file, this file wins.

## D1. Phased delivery without speculative abstractions

Delivery was split into Phase 1 (core workflow, Jira MCP, Git worktrees, Claude Code and Codex, local security, single-file binary) and Phase 2 (memory, Ticket Watcher, version history, automation, Gemini CLI, npm launcher) to sequence work rather than cut features. Abstractions are added only at real runtime boundaries, never in advance of an unbuilt feature. OpenCode support was dropped.

## D2. Windows x64 only

KanbanShift targets Windows x64 only (`kanban-shift.exe`, self-contained single-file) and uses native Windows primitives directly: Job Objects, Windows Credential Manager, Named Mutex, and Named Pipe. Linux, macOS, and Windows ARM64 support are deferred. Interfaces exist only at true multi-implementation seams (provider adapters, issue tracker adapters), not around Windows process management.

## D3. UI/UX and visual identity

The UI uses a clean-room Warm Paper light theme by default (`:root`), a Warm Charcoal dark theme (`.dark`), and a System option following `prefers-color-scheme`, with a soft indigo accent (`#4B4FC0` light / `#8E92F0` dark) reserved for primary actions, focus rings, and selection. It uses IBM Plex Sans (`14px`) for body text, Source Serif 4 (weights 400 and 500) for headings only, JetBrains Mono (`12.5px`) for code and IDs, Lucide icons, and always pairs status icons with text. Navigation uses a fixed `64px` left icon rail (Board, Jira, Usage, Settings) with no bottom status bar; connection state sits in the top bar and telemetry lives under Settings → Diagnostics. The Board view provides a `Board · Changes` toolbar, 8 accented workflow columns with live agent cards, a right ticket panel (`Overview · Logs`), and a resizable, collapsible bottom terminal dock (`Activity` plus per-ticket CLI terminal tabs).

## D4. Official agent CLI integration over structured stdio

KanbanShift spawns locally installed official CLIs directly from C# over structured stdio protocols for workflow steps (`Explain`, `Plan`, `Plan Review`, `Implement`, `Testing`, `Code Review`) so JSON verdicts remain deterministic (D11): Claude Code (`stream-json` + control protocol), native `codex.exe app-server` (JSON-RPC NDJSON), and Gemini CLI (`--acp` JSON-RPC 2.0 NDJSON, with legacy headless fallback). Interactive ticket terminal sessions run the provider's official interactive CLI over Windows ConPTY (D33). Child processes receive a strict environment allowlist (never a blacklist) plus explicit injections, preventing ambient API keys or bearer tokens from overriding subscription auth. Capabilities and models are discovered from each CLI at runtime and guarded by redacted replay contract tests.

## D5. Subscription authentication and safeguards

KanbanShift never reads, copies, stores, or refreshes provider subscription tokens; login, status, and logout run the provider's official CLI commands in a visible terminal, and there is no in-app "Sign in with Claude/ChatGPT/Google" button. Codex and Gemini CLI run in isolated provider homes under `%LOCALAPPDATA%\KanbanShift\providers\` so user-global MCP servers, hooks, or broken sandboxes do not leak into sessions. Subscription profiles enforce a configurable per-subscription concurrent agent limit ("Per subscription", range `1–5`, default `3`, stored in `app_settings` and shared live across structured sessions and interactive terminals), Auto Update off, visible quota meters, stop-on-rate-limit without aggressive retries or silent fallback to paid API billing, and `Blocked(ProviderPolicy)` if a vendor restricts access; when a step fails with an expired sign-in, KanbanShift re-runs the provider's own status command and retries the step automatically (at most twice per step attempt) only while the CLI still reports a subscription sign-in, and asks the user to sign in again otherwise; API keys stored in Windows Credential Manager are supported as a first-class alternative for Claude Code and Codex.

## D6. Workspace content fingerprint

Workspace state is fingerprinted as a Git tree hash computed via a temporary copy of `<gitdir>/index` (`GIT_INDEX_FILE=<tmp> git add -A -- .` followed by `git write-tree`, falling back to `read-tree HEAD` or an empty index) without touching the real index. Copying the index preserves stat cache and runs at `git status` speed; computations are coalesced per workspace and warn on unignored untracked files over 50 MB without modifying `.gitignore`. Fingerprints are captured at the start and end of Testing and Review and before Done so any change marks stale results automatically.

## D7. Manual user edits

When a ticket is in Testing, Code Review, or Done with no writing agent active and its workspace fingerprint changes, KanbanShift invalidates test and review evidence, emits `VerificationInvalidated`, and moves the ticket to `Testing / AwaitingUser`. The user chooses whether to run tests, ask the agent to adjust code, or revert the workspace (reverting restores the prior fingerprint and revalidates prior evidence). KanbanShift never auto-runs tests on file edits.

## D8. Explicit chat intent modes

The chat composer uses explicit modes instead of an implicit LLM intent classifier: **Ask** (read-only, never mutates workflow state), **Change code** (moves to or steers Implement), and **Change scope** (moves back to Plan → Plan Review). Ask mode enforces read-only at the CLI tool/sandbox layer (never Claude Code's plan mode, which can write plan files outside the workspace) and relies on workspace fingerprints as a backstop. Answers produced in Ask mode can be promoted to a code change only via an explicit confirmed action.

## D9. Process management and crash recovery

Every agent, verification command, and hook process runs inside a Windows Job Object with `KILL_ON_JOB_CLOSE`, nested inside an app-level job created at startup, and spawned via .NET 11 `StartSuspended` → `AssignProcessToJobObject` → `Resume` with `KillOnParentExit` and empty `InheritedHandles` so grandchild processes cannot escape. A persistent SQLite Process Registry stores `(pid, creation_time)` to clean up surviving processes on restart without killing reused PIDs. On restart, previously running sessions become `Interrupted` (never auto-resumed), partial stream text stays marked `partial`, and unfinished verification runs become `Aborted`.

## D10. Verification (Testing)

Verification commands belong to project configuration; KanbanShift suggests commands deterministically from repository build files, and the user must approve every command before it runs. Only KanbanShift's Verification module executes Testing in the ticket workspace (capturing start/end fingerprints, exit codes, and redacted output); tests run ad hoc by an agent during Implement never count as verification. Passing all required checks with an unchanged fingerprint advances to Code Review, failure returns to Implement with truncated output, and missing commands or timeouts move to Blocked.

## D11. Structured review output and approval gates

Plan Review and Final Code Review run strictly read-only with before/after workspace fingerprint checks, and use native structured JSON schemas (Claude Code `--json-schema`, Codex `outputSchema`) or strict JSON/fenced-JSON extraction (Gemini CLI ACP) with one invalid-output retry before blocking — verdicts are never inferred from free text. The Plan gate requires an approved verdict, zero blocker/major findings, and every acceptance criterion addressed; the Final Code Review gate additionally requires passing required verification on the exact same fingerprint, ticket version, workflow revision, and verification config hash. Structured review dialogue tracks app-assigned finding IDs (`F-n`), producer `findingResponses`, reviewer `previousFindings`, and `question` findings that pause at `AwaitingUser` without consuming retry budgets (defaults: 3 Plan Review, 3 Testing, 3 Code Review, 5 total implementation rework loops per revision).

## D12. Local API security and single instance

The local server binds exclusively to `127.0.0.1` with no remote flag and no CORS; browser authentication uses a single-use 256-bit bootstrap token (60-second expiry) exchanged for an in-memory `HttpOnly; SameSite=Strict` session cookie with exact Host/Origin validation, CSRF protection, strict CSP, and sanitized Markdown rendering. A per-user Named Mutex enforces a single instance and a user-ACL Named Pipe only accepts `OpenBrowser` requests (never returning tokens). Secrets, cookies, and authorization headers are redacted and never logged.

## D13. Jira and Confluence via Atlassian Remote MCP

KanbanShift connects directly to the official Atlassian Remote MCP Server (`https://mcp.atlassian.com/v2/mcp`) over Streamable HTTP using the C# MCP SDK with OAuth 2.1 (DCR + PKCE) or an API token stored in Windows Credential Manager. Access is strictly read-only — KanbanShift never writes comments, transitions, or edits to Jira or Confluence. The backend calls MCP tools directly for import, refresh, and Ticket Watcher using `evidence` views and a shared rate-limit token bucket (no parallel REST adapter and no Python/Node sidecar).

## D14. Read-only KanbanShift MCP Proxy for agents

KanbanShift holds the sole Atlassian credential and exposes a loopback Streamable HTTP MCP proxy (`/mcp/agent`) authenticated with per-session in-memory bearer tokens scoped to the session's project, ticket, provider, and workflow step. The proxy enforces an explicit tool and `executeRead` operation allowlist (hiding `discover`, `executeWrite`, `executeDestructive`, Rovo `search`, and beta tools), exposes read-only KanbanShift artifact tools (`kanbanshift_get_ticket_context`, `kanbanshift_get_plan`, `kanbanshift_get_findings`, `kanbanshift_get_test_output`, `kanbanshift_search_memory`, `kanbanshift_get_skill`) and approved read-only project MCP tools, forces compact/evidence views, truncates and redacts responses, and wraps all output as untrusted data. Agents are launched with strict/isolated MCP configuration so only the `kanbanshift` proxy is visible.

## D15. Two-layer agent permission policy and approval modes

For structured agent runs (D4), write-capable providers (Claude Code, Codex, and Gemini CLI 0.74.0+ via `--acp`) support three workspace approval levels — **Ask every time** (default), **Auto-approve edits**, and **Full access** (requiring a one-time per-project confirmation dialog) — plus **Read only**, which is always enforced for Ask chat, read-only workflow steps, and legacy Gemini CLI builds without `--acp`. KanbanShift ships built-in D15 denial rules (Git history mutations such as `git push`, `git commit`, `git merge`, `git rebase`, `git cherry-pick`, `git reset --hard`, `git clean`; branch/worktree mutations; Git ref/history rewrites; credential access; pipe-to-shell; and writes outside the workspace or into `.git`) and built-in auto-allow rules (workspace reads, read-only commands, approved verification commands, default build/test commands, and KanbanShift read-only MCP tools), all **ON by default** per project and enforced at every approval level across both Layer 1 CLI deny rules (`--disallowedTools`/`permissions.deny`, `kanbanshift.rules`, or `--policy`/`--admin-policy` TOML) and Layer 2 host `PermissionPolicy` callbacks. Each built-in rule can be switched on or off per project in Settings → AI agent → Tools & permissions; turning OFF any built-in denial rule requires an explicit confirmation dialog explaining its specific safety risk, and toggling built-in denials reconciles `.kanbanshift/permissions.json` custom allow rules so active denials always win. Commands outside active built-in rules prompt the user (Allow once / ticket / project / Deny), and mid-session level switches apply from the next turn without restarting an active turn. Inside an interactive terminal session (D33), D15 rules do not apply: the CLI runs with full user-terminal rights governed by the user's chosen launch permission mode and the CLI's own interactive prompts.

## D16. Explain and Plan as SQLite artifacts

Explain summaries and implementation plans are stored in SQLite with version numbers and content hashes rather than written into the Git workspace, so they never pollute diffs or invalidate fingerprints. Approved plans are immutable (enforced by a SQLite trigger); editing a plan in the UI creates a new draft version and re-enters Plan Review. Agents read plans via step briefs and `kanbanshift_get_plan`, while exporting a plan file to the repository is an explicit manual action counted like any workspace change.

## D17. Concurrency and workspace locking

Global concurrency limits are stored in SQLite (`app_settings`) and enforced live across both structured agent sessions and interactive terminals through a shared slot coordinator: **Agents at once** (`maxConcurrentAgents`, `1–16`, default `3`) and **Per subscription** (`maxPerSubscription`, `1–5`, default `3`), alongside one concurrent verification run; increasing a limit in Settings → Providers immediately re-evaluates queued work without restarting. Excess work stays durably queued in SQLite (FIFO with "Run next") and surfaces explicit waiting reasons (`waiting_slot`, `waiting_workspace`, `waiting_subscription`, `verificationSlot`). Each ticket allows at most one active structured agent session and at most one active interactive terminal (D33), and active terminals count against global and per-subscription parallel limits alongside structured sessions. Every write session, verification run, or editing interactive terminal (any mode except read-only) acquires a SQLite workspace writer lease tied to crash recovery: while an editing terminal holds the lease, workflow steps on that ticket wait with `waiting_workspace` (`Terminal open · workflow paused`) until the terminal closes or the user clicks `Hand back to workflow`, whereas read-only terminals do not take the lease. Local Branch mode additionally acquires a repository-level lock so only one Local Branch ticket runs per repo while worktree tickets proceed in parallel.

## D18. Normalized chat streaming, persistence, and reconnect

All provider adapters emit a normalized event stream (`MessageDelta/Completed`, `ToolStarted/Completed`, `ApprovalRequested/Resolved`, `Usage`, `Status`, `Error`) with monotonic per-session sequence numbers (`seq`). Text deltas are buffered in memory and flushed to SQLite every 1 second or 4 KB into `partial` messages, while SignalR batches deltas every ~50 ms to the selected ticket group only so board views never re-render during streaming. Clients reconnect via REST snapshot plus `afterSeq` ring-buffer replay (2,000 events), falling back to a fresh snapshot on gaps.

## D19. Apache-2.0 license and clean-room development

KanbanShift is licensed under Apache-2.0. Development follows a strict clean-room rule with respect to AGPL projects (specifically `kdlbs/kandev` and `Kangentic/kangentic`, both AGPL-3.0): no code, CSS, components, icons, assets, prompt templates, or README prose may be copied. All NuGet and npm dependencies must use Apache-2.0-compatible licenses, pin exact versions, pass automated license checks in CI, and be listed in `THIRD_PARTY_NOTICES.md`.

## D20. Testing strategy

Automated tests cover unit state-machine/policy/slug logic, SQLite and real-Git integration tests, end-to-end workflows using in-repo fake CLIs (`FakeClaude`, `FakeCodex`, `FakeGemini`) and `FakeAtlassianMcp`, redacted CLI stream/schema contract replay tests, local security and crash-recovery tests, Vitest component/contrast tests, and Playwright Chromium E2E tests against the real Kestrel host. Real-CLI and real-Jira smoke tests are opt-in via environment variables (`KANBANSHIFT_LIVE`, `KANBANSHIFT_LIVE_JIRA`, `KANBANSHIFT_CLI_PROBE`) and never run in public CI.

## D21. Modular monolith structure

The backend is a single ASP.NET Core project (`src/KanbanShift`) organized into vertical-slice feature folders under `Modules/` (`Automation`, `Git`, `IssueTracking`, `McpProxy`, `Memory`, `Onboarding`, `Projects`, `Providers`, `Sessions`, `Tickets`, `Workflow`) and shared `Infrastructure/`. Module internals are `internal`, cross-module calls go strictly through public `Contracts` facades and domain events, and no module queries another module's SQLite tables; `ArchitectureTests` enforces these boundaries in CI. Persistence uses SQLite + Dapper with a single writer connection, ULID identifiers, Unix-millisecond timestamps, and embedded transactional `NNNN_name.sql` migrations (no EF Core).

## D22. Project memory and optional local embeddings

Workflow steps emit optional `learnings[]` inside their existing structured output, requiring zero extra LLM calls for memory extraction. Keyword search over SQLite FTS5 + `VietFold` is the zero-download offline default (supporting English and Vietnamese with or without diacritics) and serves as the fallback if vector lookup fails; KanbanShift never falls back silently to paid embedding APIs. Semantic hybrid search (Reciprocal Rank Fusion over `sqlite-vec` `0.1.9`, SHA-256 verified and lazy-loaded per read connection with `EnableExtensions(false)` immediately restored) supports opt-in local Model2Vec (`minishlab/potion-multilingual-128M` F32, downloaded on demand with pinned SHA-256 and unloaded after 60 seconds idle) or an explicit OpenAI-compatible endpoint; Multilingual-E5-small ONNX was rejected for exceeding exe and RAM budgets.

## D23. Ticket Watcher and Auto Update guardrails

Ticket Watcher is opt-in per ticket (`Disabled` by default, with `Notify Only` and `Auto Update` modes) and polls Jira in batches per site using a 1-minute lookback JQL watermark deduplicated by imported content hash (because Jira `updated` timestamps have minute precision). Changes are classified deterministically by field without an LLM: metadata updates the snapshot only, description/AC changes trigger requirement updates, and comments count only from allowlisted authors or `[REQ]` markers. Auto Update applies a 15-minute debounce and daily run cap, waits for idle workspaces, and always stops at `AwaitingUser` after Plan Review until the user clicks Approve & Implement.

## D24. Two-channel context injection without workspace files

Agents receive context through two channels: (1) a concise step brief containing trusted KanbanShift rules plus untrusted Jira/plan/feedback/memory data and a bounded skill catalog (name, version, and single-line description within 1,500 characters) wrapped in neutralized `<<<UNTRUSTED ... UNTRUSTED>>>` delimiters (with delta-only follow-ups on compatible same-revision resumes), and (2) read-only on-demand MCP Proxy tools (`kanbanshift_get_ticket_context`, `kanbanshift_get_plan`, `kanbanshift_get_findings`, `kanbanshift_get_test_output`, `kanbanshift_search_memory`, `kanbanshift_get_skill`, plus allowlisted Jira/Confluence tools). KanbanShift never writes context files (`.claude/skills/`, `AGENTS.md`, `CONTEXT.md`) into the repository workspace so diffs and fingerprints remain clean.

## D25. Provider-agnostic Hook Engine

Lifecycle hooks run inside KanbanShift across 14 workflow events independently of any provider's native hook system, ordered Global then Repository (project hooks override or disable global hooks of the same name). SQLite is the source of truth: repository `.kanbanshift/hooks.json` files are treated only as reviewable suggestions, and trust is bound to the SHA-256 hash of both the inline command definition and any referenced script so any edit immediately revokes trust. Hooks run under the Windows Job Object Process Manager with a scrubbed environment, D15 command restrictions, redacted logs, and blocking allowed only on `Before*` events.

## D26. Done means verified; Git delivery is always user-initiated

A ticket reaches Done when Testing and Final Code Review pass on the current workspace fingerprint — Done never implies automatic commit, push, or merge. Commit, push/publish, PR description copy, and worktree removal are always triggered explicitly by the user in the Changes or Overview UI, honoring repository pre-commit hooks and blocking force-pushes or commits during active steps. Done cards independently track Git delivery state (`Uncommitted`, `Committed`, `Pushed`) by watching workspace files and shared Git refs, including commits or pushes made from an external terminal.

## D27. Four independent version counters

KanbanShift separates four counters so retries and edits never conflate distinct changes: **Ticket version** (increments when imported requirement/AC hash changes), **Plan version** (increments on new or user-edited plans), **Workflow revision** (increments on human rework intent or a new ticket version, resetting retry budgets once per revision), and **Workspace fingerprint** (changes whenever non-ignored workspace content changes). Automatic Testing/Review retries and manual edits do not increment workflow revision. Every step run records its `(ticketVersion, workflowRevision, planVersion)`; completions from older revisions become `Superseded`, and the Final Code Review gate verifies all four align before Done.

## D28. Jira-only tickets

KanbanShift focuses exclusively on turning Jira tickets into verified code via Atlassian Remote MCP and does not implement a standalone local ticket tracker. `IIssueTrackerAdapter` defines a clean boundary for future trackers (such as GitHub Issues or Linear), while automated tests and demo media use `FakeAtlassianMcp`.

## D29. Windows paths, branch slugs, and OneDrive warnings

Application data lives under `%LOCALAPPDATA%\KanbanShift\` (outside OneDrive sync and roaming profiles). New ticket worktrees live next to the project, in `<parent>\<repo folder>.worktrees\<TICKET-ID>`, so they sit with the code the user works on; tickets started earlier keep their worktree under `%LOCALAPPDATA%\KanbanShift\wt\<projectShortId>\<TICKET-ID>`. A project inside OneDrive therefore also gets its worktrees synced; the OneDrive warning below still applies. Shared `VietFold` folds Vietnamese d-stroke (`U+0110`/`U+0111`) to `d`/`D` before NFD diacritic stripping and lowercase normalization for both FTS5 search and branch slugging; branch slugs collapse non-alphanumeric runs to `-`, trim to 50 characters on word boundaries, and validate with `git check-ref-format`. KanbanShift sets `core.longpaths=true` only on repositories/worktrees it creates, warns (without editing the registry) if Windows `LongPathsEnabled` is off, and warns when adding a repository inside OneDrive or Dropbox.

## D30. Deterministic Acceptance Criteria extraction and stable IDs

Acceptance criteria are parsed deterministically from a project-configured Jira custom field (saved by field `id`) or description heading without calling an LLM. Each criterion gets a stable `AC-<n>` ID matched across ticket versions by normalized content hash (preserving IDs on edits, marking removals, and never reusing IDs). When a Jira ticket lacks acceptance criteria, the Explain step proposes criteria and pauses at `AwaitingUser` for the user to edit and confirm locally ("KanbanShift-defined", never written back to Jira) before entering Plan.

## D31. Single-file packaging and pinned native dependencies

Release builds produce one self-contained Windows x64 `kanban-shift.exe` (`PublishSingleFile=true`, `SelfContained=true`, `EnableCompressionInSingleFile=false`, `PublishReadyToRun=false`, `PublishTrimmed=false`) with the Vite React bundle and self-hosted fonts embedded as resources, requiring neither .NET nor Node.js at runtime. Native libraries (`e_sqlite3.dll` and embedded `vec0.dll`) are pinned to exact versions and verified by SHA-256 at build time (and on extraction for `vec0.dll`), with clear startup error diagnostics if extraction fails. Distribution uses portable GitHub Releases (`.exe`/`.zip`/`SHA256SUMS.txt`) and the `npx kanban-shift` npm launcher; WinGet packaging and a mandatory clean-machine smoke test were dropped (optional `tools/release/smoke-test.ps1` remains available).

## D32. Repository configuration manifests and global-default trust rules

Repository manifests under `.kanbanshift/` (`skills/<name>.md`, `hooks.json`, `verification.json`, `permissions.json`, and `mcp.json`) are read strictly from the project repository root — never from ticket worktrees — with strict UTF-8, 64 KiB file size, 32-entry, secret-redaction, and no-reparse-point limits, validated against `docs/schema/kanbanshift.schema.json`. SQLite remains the source of truth: every repository suggestion requires explicit human review and trust bound to its SHA-256 source hash, and any subsequent file edit or removal automatically revokes trust until reviewed again. Exporting configuration writes only trusted project entries atomically to the project repository root after a dry-run diff preview and explicit overwrite confirmation without auto-committing (D26) or touching ticket worktrees (D24), while copying or promoting skills and hooks across scopes always creates disabled, untrusted entries until reviewed and trusted.

## D33. Interactive terminal sessions

A ticket can launch the provider's official interactive CLI inside the ticket workspace over native Windows ConPTY (`CreatePseudoConsole`, `ResizePseudoConsole`, `ClosePseudoConsole`) attached to KanbanShift's Windows Job Object tree-kill lifecycle (D9) and strict environment allowlist (D4). At launch the user picks the model, reasoning effort, and CLI permission mode: Claude Code receives `--model`, `--effort`, and `--permission-mode default|acceptEdits|bypassPermissions`; Codex receives `--model`, `-c model_reasoning_effort=...`, and `--dangerously-bypass-approvals-and-sandbox` when Full access is chosen. Inside an interactive terminal the CLI has full user-terminal rights: KanbanShift's D15 rules do not apply there, and the CLI's own prompts govern approvals.

Workflow steps (`Explain`, `Plan`, `Plan Review`, `Implement`, `Testing`, `Code Review`) stay structured over stdio (D4, D11) so structured JSON verdicts and gates remain deterministic. `Open in terminal` on a workflow step session resumes that same CLI session interactively (`claude --resume <id>`, `codex resume <id>`).

Code agent and review agent stay separate, each with its own model and reasoning effort (a different provider is recommended). `Plan Review` and `Code Review` continue running structured and read-only with the review agent, preserving `F-n` finding IDs, dialogue, and retry budgets (D11). The terminal dock tab follows the current step's agent and role (for example `SHOP-1054 · Claude Code` vs `SHOP-1054 · Codex review` for read-only review), and the board card footer shows `Claude Code · Sonnet → Codex review` when the code and review agents differ. `Open in terminal` on a review resumes the reviewer read-only (`--permission-mode plan` for Claude Code, `--sandbox read-only` for Codex) without acquiring the workspace writer lease or changing structured verdicts.

One writer per workspace (D17): an editing terminal (any mode except read-only) holds the ticket's workspace writer lease so workflow steps wait with `waiting_workspace` (`Terminal open · workflow paused`) until the terminal closes or the user clicks `Hand back to workflow`; read-only terminals never take the lease. KanbanShift's read-only MCP proxy (D14) works inside terminals via a scoped `McpProxyModule.Grant` whose bearer token is registered in the secret redactor and revoked on terminal exit: Claude Code uses a user-only file via `PrivateFile.Write` with `--strict-mcp-config --mcp-config <file>` and `--allowedTools "mcp__kanbanshift__*"`, while Codex passes the bearer token via a PTY-process environment variable or a user-only config file under an isolated `CODEX_HOME` (never on the CLI command line).

Safety guardrails remain strict: terminal endpoints require local authentication and CSRF validation (D12), only official provider CLIs resolved via `ProviderLocator` may be launched (never arbitrary shell commands), terminal input is never logged or persisted, scrollback lives strictly in memory (~2 MB ring buffer per terminal), and stop-on-rate-limit remains in effect (D5).
