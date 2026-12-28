# D45. Lead side chat and approval gates

[Back to the decision index](../decisions.md)

While a ticket's workflow runs, the user can talk with the ticket's Lead through `/api/tickets/{ticketId}/lead-chat`. Each question runs one at a time in a read-only (`readOnly` / `Ask`) copy of the Lead's conversation when the CLI supports fork, using step name `leadChat` and a per-message group so workflow steps, summaries, memory, and conversation search do not pick up side-chat turns.

When the CLI loses a forked conversation (`ResumeNotFound`), the question is retried once on a fresh session. Otherwise failures and restarts leave messages `failed` or `interrupted` until the user retries them (D9). A client-supplied `requestId` prevents duplicate questions on retry.

**Structured answers and proposals.** The side chat returns JSON matching `LeadChatBrief.Schema`: an `answer` plus an optional `proposal` of kind `code` or `scope` with `summary`, `instructions`, `impact`, and `unchanged`. Proposals are stored in SQLite (`lead_proposals`) with an append-only audit trail (`lead_proposal_events`), a `content_hash` over the proposal content and basis snapshot (`projectId`, `ticketId`, `ticketVersion`, `revision`, `column`, `planVersion`, `planHash`, `stepRunId`), and an expiry (`LeadProposalLifetime`, default 24 hours).

**Explicit user approval gates.**
- Nothing runs from a chat message or automatically, even when project approval mode is `fullAccess`. Agents have no MCP tool or endpoint access to approve proposals.
- Only `POST /api/tickets/{ticketId}/lead-chat/proposals/{id}/{action}` (`approve`, `reject`, `retry`) with the exact matching `contentHash` changes a proposal's state.
- `reject` ends a `pending` proposal; approving a rejected, expired, or stale proposal fails with conflict.
- Proposals become `stale` when the ticket moves or changes version, the workflow revision changes or is cancelled, the active plan version/hash changes, or the basis step run ends. Time never approves: past `expiresAt`, a proposal becomes `expired`.
- Repeat `approve` calls are idempotent and never trigger a second apply or retry a `failed` proposal. Only explicit `retry` retries an `approved` or `failed` proposal.
- On restart, `waitingSafePoint` proposals return to `approved` with a problem note and wait for the user to retry.

**Safe-point application.** After approval, `WorkspaceWriter.RunAtSafePointAsync` waits without interrupting any running agent, team, test, or chat turn, acquires the workspace lease, waits for `index.lock` to clear, saves a `Takeover` checkpoint, and then re-validates hash, expiry, and staleness inside the write transaction before applying `ReworkCommand`.
- If the checkpoint fails or the user cancels the wait via `cancel-takeover`, nothing changes and the proposal becomes `failed` with the problem recorded.
- For `code` proposals, the Lead applies the instructions at the next safe point; for `scope` proposals, the workflow returns to `plan` so the user must still review and approve the new plan (D11).
