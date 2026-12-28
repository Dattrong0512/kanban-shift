# Architecture and Design Decisions

This file is the index. Each decision has a one-line rule here and full detail in [`decisions/`](decisions/). Code comments formatted as `Dn` (for example `(D15)`) refer to these numbers. When code comments or other docs conflict with a decision, the decision wins. When code conflicts with a decision, fix one of them in the same change.

Read this index before changing code. Open a detail file only for the area you touch.

## D1. Phased delivery without speculative abstractions

Add abstractions only at real runtime boundaries, never ahead of an unbuilt feature. → [D01](decisions/D01-phased-delivery-without-speculative-abstractions.md)

## D2. Windows x64 and macOS

Windows x64 and macOS from one code base; use the primitives of each system directly, macOS ones in `Infrastructure/MacOs/`. → [D02](decisions/D02-windows-x64-and-macos.md)

## D3. UI/UX and visual identity

Violet accents with dark as the default, color-coded workflow stages, Inter + Geist Mono in six text sizes, six primary sidebar destinations (Chat-first by default) plus contextual Memory and ticket list, split panes with tabs, actions always in view, Lucide icons, status = icon + text. → [D03](decisions/D03-ui-ux-and-visual-identity.md)

## D4. Official agent CLI integration over structured stdio

Workflow steps spawn the official CLIs over structured stdio with a strict environment allowlist; interactive terminals use ConPTY or a macOS pseudo terminal. → [D04](decisions/D04-official-agent-cli-integration-over.md)

## D5. Subscription authentication and safeguards

Never store provider subscription tokens, except a long-lived Claude token that the user pastes, in the system credential store; login runs the official CLI; stop on rate limit, never fall back to paid API. → [D05](decisions/D05-subscription-authentication-and-safeguards.md)

## D6. Workspace content fingerprint

Workspace state is a Git tree hash computed on a temporary index copy, captured around Testing, Review and Done. → [D06](decisions/D06-workspace-content-fingerprint.md)

## D7. Manual user edits

A fingerprint change after Testing invalidates evidence and waits for the user; never auto-run tests on edits. → [D07](decisions/D07-manual-user-edits.md)

## D8. Explicit chat intent modes

Chat uses explicit Ask / Change code / Change scope modes; Ask is read-only at the CLI layer. The model selector changes the ticket's Lead from the next turn. → [D08](decisions/D08-explicit-chat-intent-modes.md)

## D9. Process management and crash recovery

Every child process runs in a kill-on-close Job Object (a followed process tree on macOS), except the terminals of the daemon; restart marks other sessions `Interrupted`, never auto-resumes. → [D09](decisions/D09-process-management-and-crash-recovery.md)

## D10. Verification (Testing)

Only the Verification module runs user-approved commands; agent-run tests never count as verification. → [D10](decisions/D10-verification-testing.md)

## D11. Structured review output and approval gates

Reviews are read-only and return schema-validated JSON; verdicts are never inferred from free text. The host checks the plan, and the user approves it before code changes. → [D11](decisions/D11-structured-review-output-and-approval.md)

## D12. Local API security and single instance

Bind to `127.0.0.1` only, single-use bootstrap token, strict CSP, CSRF, never log secrets. → [D12](decisions/D12-local-api-security-and-single.md)

## D13. Jira and Confluence via Atlassian Remote MCP

Jira and Confluence are read through the official Atlassian Remote MCP only, strictly read-only. → [D13](decisions/D13-jira-and-confluence-via-atlassian.md)

## D14. Read-only KanbanShift MCP Proxy for agents

Agents see the scoped `kanbanshift` proxy with read-only context and narrowly scoped QA and worker tools; KanbanShift holds the Atlassian credential. → [D14](decisions/D14-read-only-kanbanshift-mcp-proxy.md)

## D15. Two-layer agent permission policy and approval modes

Built-in deny rules (Git history, credentials, writes outside workspace) apply at both CLI and host layers for structured runs; not inside interactive terminals. → [D15](decisions/D15-two-layer-agent-permission-policy.md)

## D16. Explain and Plan as SQLite artifacts

Explain and plans live in SQLite, not the workspace; approved plans are immutable and only the current plan is kept. → [D16](decisions/D16-explain-and-plan-as-sqlite.md)

## D17. Concurrency and workspace locking

One writer per workspace via a SQLite lease; global and per-subscription limits apply to sessions and terminals. → [D17](decisions/D17-concurrency-and-workspace-locking.md)

## D18. Normalized chat streaming, persistence, and reconnect

Adapters emit one normalized event stream with `seq`; reconnect via snapshot plus `afterSeq` replay. → [D18](decisions/D18-normalized-chat-streaming-persistence-and.md)

## D19. Apache-2.0 license and clean-room development

Apache-2.0; never copy from AGPL projects (`kdlbs/kandev`, `Kangentic/kangentic`); pinned, license-checked dependencies. → [D19](decisions/D19-apache-2-0-license-and.md)

## D20. Testing strategy

Unit, SQLite/Git integration, fake-CLI end-to-end, contract replay, Vitest and Playwright; live tests are opt-in only. → [D20](decisions/D20-testing-strategy.md)

## D21. Modular monolith structure

One host; modules expose only `Contracts`; a module owns its tables; Dapper, one writer, ULID, Unix ms. → [D21](decisions/D21-modular-monolith-structure.md)

## D22. Project memory and optional local embeddings

Learnings and replies are saved directly as verified memory (no review queue since v0.8.1); FTS5 offline search by default. → [D22](decisions/D22-project-memory-and-optional-local.md)

## D23. Ticket Watcher and Auto Update guardrails

Ticket Watcher defaults to off. Manual notifies, legacy Auto plans only, and Auto change code permits one reviewed implementation per eligible update. → [D23](decisions/D23-ticket-watcher-and-auto-update.md)

## D24. Two-channel context injection without workspace files

Context goes through the step brief and read-only MCP tools; never write `AGENTS.md` or skills into ticket workspaces. → [D24](decisions/D24-two-channel-context-injection-without.md)

## D25. Provider-agnostic Hook Engine

Hooks run inside KanbanShift, trust is bound to the SHA-256 of the definition, any edit revokes trust. → [D25](decisions/D25-provider-agnostic-hook-engine.md)

## D26. Done means verified; Git delivery is always user-initiated

Done means verified, or it says **Not verified** when the user skipped Testing or Code Review; commit, push and merge in the product are always explicit user actions. A pull request merges only on a click, for the exact commit on the screen. → [D26](decisions/D26-done-means-verified-git-delivery.md)

## D27. Four independent version counters

Ticket version, plan version, workflow revision and workspace fingerprint are separate; stale completions become `Superseded`. → [D27](decisions/D27-four-independent-version-counters.md)

## D28. Jira-only tickets

Tickets come from Jira only; `IIssueTrackerAdapter` is the seam for future trackers. → [D28](decisions/D28-jira-only-tickets.md)

## D29. Windows paths, branch slugs, and OneDrive warnings

App data under `%LOCALAPPDATA%\KanbanShift\`, worktrees next to the repo, deterministic branch slugs, warn on OneDrive. → [D29](decisions/D29-windows-paths-branch-slugs-and.md)

## D30. Deterministic Acceptance Criteria extraction and stable IDs

Acceptance criteria are parsed deterministically and keep stable IDs across ticket versions. → [D30](decisions/D30-deterministic-acceptance-criteria-extraction-and.md)

## D31. Single-file packaging and pinned native dependencies

The backend is one self-contained program inside the desktop installer; native libraries pinned and SHA-256 verified; never commit binaries. → [D31](decisions/D31-single-file-packaging-and-pinned.md)

## D32. Repository configuration manifests and global-default trust rules

`.kanbanshift/` manifests are suggestions only; SQLite is the source of truth and trust is bound to a source hash. → [D32](decisions/D32-repository-configuration-manifests-and-global.md)

## D33. Interactive terminal sessions

Ticket terminals run official CLIs or allowlisted PowerShell over ConPTY; one writable terminal per ticket; PTY output never stored. → [D33](decisions/D33-interactive-terminal-sessions.md)

## D34. Test reports and evidence

Reports and evidence are added without changing the approved command; only its exit code decides. Evidence lives outside the workspace and is deleted only by the user's choice. → [D34](decisions/D34-test-reports-and-evidence.md)

## D35. Test triage, test protection and acceptance checks

Every failed run gets a cause that picks the next step and never makes a pass. Changed existing tests need approval of the exact diff, checked again before Done. → [D35](decisions/D35-test-triage-protection-and-acceptance.md)

## D36. Browser QA started by the user

The user starts it and it never blocks Done. The host drives a browser that is locked to one loopback address; the agent has no shell. → [D36](decisions/D36-browser-qa.md)

## D37. Formal verification with Z3

An agent writes the rules of a ticket as logic and Z3 looks for a case that breaks one. It proves the model, not the code. Done needs it, or the user's reason why it does not apply. → [D37](decisions/D37-formal-verification.md)

## D38. Agent teams for Implement and Code Review

One agent by default, or a Lead with up to ten workers. Workers have their own worktree and talk only through the host, which integrates the work and decides about reviews. → [D38](decisions/D38-agent-teams.md)

## D39. One Lead per ticket

The same agent explains, plans, implements, chats and reworks. The user changes its provider, model and effort at any time; the app never does. → [D39](decisions/D39-one-lead-per-ticket.md)

## D40. Shared context of a ticket

Agents hand over structured, versioned facts in SQLite. Conversations, diffs and logs are never copied between agents. → [D40](decisions/D40-shared-context.md)

## D41. Desktop app, terminal daemon and updates

An Electron window (language, updates, notifications, local `whisper.cpp` dictation), the C# backend and a Node daemon for terminals, each able to end without the next. GitHub Releases is the only download. An update never interrupts work. → [D41](decisions/D41-desktop-app-and-terminal-daemon.md)

## D42. Chat and Terminal show the same CLI

One process of Claude Code or Codex for both views. Text is typed only when the CLI waits for a prompt; the transcript is the final word. → [D42](decisions/D42-chat-on-the-terminal.md)

## D43. One writer, many readers

While a workflow writes, the chat reads. The user chooses to wait, to pause and take over at a safe point after a checkpoint, or to cancel. → [D43](decisions/D43-one-writer-many-readers.md)

## D44. Project chats without a ticket

One agent chats in the folder of a project, found by the project's id. No hidden ticket, no workflow, no team; another project cannot reach the chat. → [D44](decisions/D44-project-chats-without-a-ticket.md)

## D45. Lead side chat and approval gates

The user chats with the ticket's Lead in a read-only fork while the workflow runs. Proposed `code` or `scope` changes run only after explicit user approval of the exact hash and basis at a safe point with a checkpoint; time and agents never approve. → [D45](decisions/D45-lead-side-chat-and-approval-gates.md)
