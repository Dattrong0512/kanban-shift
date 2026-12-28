using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.Workflow;

/// <summary>D45: explicit proposal persistence, validation, user decisions, audit trail and safe-point application.</summary>
internal sealed partial class LeadChat
{
    private const string ProposalColumns = """
        id, message_id, ticket_id, kind, summary, instructions, impact, unchanged, basis_json, content_hash, state, problem, decided_by,
        created_at, expires_at, decided_at, applied_at, applied_revision
        """;

    private sealed record ProposalRow(
        string Id,
        string Message_Id,
        string Ticket_Id,
        string Kind,
        string Summary,
        string Instructions,
        string Impact,
        string Unchanged,
        string Basis_Json,
        string Content_Hash,
        string State,
        string? Problem,
        string? Decided_By,
        long Created_At,
        long Expires_At,
        long? Decided_At,
        long? Applied_At,
        long? Applied_Revision)
    {
        public LeadProposalBasisDto Basis => JsonSerializer.Deserialize<LeadProposalBasisDto>(Basis_Json, EventEnvelope.Json)!;

        public LeadProposalDto ToDto(IReadOnlyList<LeadProposalEventDto> events) => new(
            Id,
            Message_Id,
            Kind,
            Summary,
            Instructions,
            Impact,
            Unchanged,
            HandlingOf(Kind),
            Basis,
            Content_Hash,
            State,
            Problem,
            Decided_By,
            Created_At,
            Expires_At,
            Decided_At,
            Applied_At,
            (int?)Applied_Revision,
            events);
    }

    private sealed record ProposalEventRow(string Id, string Proposal_Id, string Type, string Actor, string? Detail, long At)
    {
        public LeadProposalEventDto ToDto() => new(Id, Type, Actor, Detail, At);
    }

    private static string HandlingOf(string kind) => kind == LeadProposalKinds.Scope
        ? "After approval, the workflow returns to Plan so you can review and approve the new plan."
        : "After approval, the Lead applies this change at the next safe point.";

    private static string ComputeContentHash(LeadChatBrief.Proposal proposal, LeadProposalBasisDto basis)
    {
        var canonical = JsonSerializer.Serialize(new
        {
            proposal.Kind,
            proposal.Summary,
            proposal.Instructions,
            proposal.Impact,
            proposal.Unchanged,
            basis,
        }, EventEnvelope.Json);
        return StepContracts.Hash(canonical);
    }

    // ================================================================ reading and basis

    private async Task<LeadProposalBasisDto> CaptureBasisAsync(string ticketId, WorkflowDto workflow, CancellationToken ct)
    {
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false)
            ?? throw new WorkflowException("not_found", "Ticket not found.");
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var stepRunId = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
            """
            SELECT id FROM step_runs WHERE ticket_id = @ticketId
            ORDER BY CASE WHEN status = 'running' THEN 0 ELSE 1 END, started_at DESC, rowid DESC LIMIT 1
            """, new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return new LeadProposalBasisDto(
            workflow.ProjectId,
            ticketId,
            ticket.Version,
            workflow.Revision,
            WorkflowEngine.ColumnDb(workflow.Column),
            workflow.Plan?.Version,
            workflow.Plan?.Hash,
            stepRunId);
    }

    private async Task<List<LeadProposalDto>> ProposalsAsync(string ticketId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = (await c.QueryAsync<ProposalRow>(new CommandDefinition(
            $"SELECT {ProposalColumns} FROM lead_proposals WHERE ticket_id = @ticketId ORDER BY created_at, rowid", new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false)).ToList();
        if (rows.Count == 0)
        {
            return [];
        }

        var events = (await c.QueryAsync<ProposalEventRow>(new CommandDefinition(
            """
            SELECT e.id, e.proposal_id, e.type, e.actor, e.detail, e.at
            FROM lead_proposal_events e
            JOIN lead_proposals p ON p.id = e.proposal_id
            WHERE p.ticket_id = @ticketId
            ORDER BY e.at, e.rowid
            """, new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false)).ToLookup(e => e.Proposal_Id, e => e.ToDto());
        return [.. rows.Select(r => r.ToDto([.. events[r.Id]]))];
    }

    private async Task<ProposalRow?> ReadProposalAsync(string ticketId, string proposalId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QueryFirstOrDefaultAsync<ProposalRow>(new CommandDefinition(
            $"SELECT {ProposalColumns} FROM lead_proposals WHERE id = @proposalId AND ticket_id = @ticketId", new
            {
                proposalId,
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
    }

    private async Task AddEventAsync(SqliteConnection c, SqliteTransaction tx, string proposalId, string type, string actor, string? detail = null) =>
        await c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO lead_proposal_events(id, proposal_id, type, actor, detail, at)
            VALUES (@id, @proposalId, @type, @actor, @detail, @now)
            """, new
            {
                id = Ulid.NewUlid(time.GetUtcNow()),
                proposalId,
                type,
                actor,
                detail = detail is null ? null : redactor.Redact(detail),
                now = Now(),
            }, tx)).ConfigureAwait(false);

    // ================================================================ expiry and staleness

    private async Task<string?> StaleReasonAsync(SqliteConnection c, SqliteTransaction? tx, LeadProposalBasisDto basis, CancellationToken ct)
    {
        var ticket = await tickets.GetAsync(basis.TicketId, ct).ConfigureAwait(false);
        if (ticket is null)
        {
            return "The ticket no longer exists.";
        }

        if (!string.Equals(ticket.ProjectId, basis.ProjectId, StringComparison.Ordinal))
        {
            return "The ticket moved to another project.";
        }

        if (ticket.Version != basis.TicketVersion)
        {
            return "The ticket changed since this proposal was written. Ask the Lead to review the new version.";
        }

        var row = await c.QueryFirstOrDefaultAsync<WorkflowEngine.Row>(new CommandDefinition(
            """
            SELECT ticket_id, project_id, col, substate, reason, detail, revision, used_testing, used_code_review, used_implementation,
                invalid_retries, workspace_path, workspace_mode, branch, code_provider, code_profile_id, review_provider, review_profile_id, started_at, updated_at,
                pending_ticket_version, auto_version, code_model, code_effort, review_model, review_effort, base_branch, base_sha,
                implement_source, implement_ticket_version, implement_revision, skipped_steps, team_json, reviewer_changed_at
            FROM ticket_workflow WHERE ticket_id = @ticketId
            """, new
            {
                ticketId = basis.TicketId,
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
        if (row is null || row.Col == "backlog")
        {
            return "The ticket is no longer in the workflow.";
        }

        if (row.Revision != basis.Revision)
        {
            return "The workflow moved to a new revision since this proposal was written.";
        }

        if (row.Reason == WorkflowReasons.Cancelled)
        {
            return "The workflow run was cancelled.";
        }

        var plan = await c.QueryFirstOrDefaultAsync<(long Version, string Hash)>(new CommandDefinition(
            """
            SELECT version, hash FROM plans
            WHERE ticket_id = @ticketId AND status <> 'superseded'
            ORDER BY version DESC LIMIT 1
            """, new
            {
                ticketId = basis.TicketId,
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
        int? currentPlanVersion = plan.Hash is null ? null : (int)plan.Version;
        string? currentPlanHash = plan.Hash;
        if (currentPlanVersion != basis.PlanVersion || !string.Equals(currentPlanHash, basis.PlanHash, StringComparison.Ordinal))
        {
            return "The plan changed since this proposal was written. Ask the Lead to review the new plan.";
        }

        if (basis.StepRunId is not null)
        {
            var runStatus = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT status FROM step_runs WHERE id = @stepRunId AND ticket_id = @ticketId", new
                {
                    stepRunId = basis.StepRunId,
                    ticketId = basis.TicketId,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (runStatus is null or "cancelled" or "superseded")
            {
                return "The workflow run ended before this proposal was applied.";
            }
        }

        return null;
    }

    private async Task RefreshProposalsAsync(string ticketId, bool includeWaiting, CancellationToken ct)
    {
        List<ProposalRow> open;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            var states = includeWaiting ? "('pending', 'approved', 'failed', 'waitingSafePoint')" : "('pending', 'approved', 'failed')";
            open = [.. await c.QueryAsync<ProposalRow>(new CommandDefinition(
                $"SELECT {ProposalColumns} FROM lead_proposals WHERE ticket_id = @ticketId AND state IN {states}", new
                {
                    ticketId,
                }, cancellationToken: ct)).ConfigureAwait(false)];
        }

        if (open.Count == 0)
        {
            return;
        }

        var now = Now();
        var cancelWait = false;
        var changed = false;
        await db.WriteAsync(async (c, tx) =>
        {
            foreach (var proposal in open)
            {
                var stale = await StaleReasonAsync(c, tx, proposal.Basis, ct).ConfigureAwait(false);
                if (stale is not null)
                {
                    var updated = await c.ExecuteAsync(new CommandDefinition(
                        "UPDATE lead_proposals SET state = @state, problem = @problem WHERE id = @id AND state IN ('pending', 'approved', 'failed', 'waitingSafePoint')",
                        new
                        {
                            id = proposal.Id,
                            state = LeadProposalStates.Stale,
                            problem = redactor.Redact(stale),
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                    if (updated == 1)
                    {
                        await AddEventAsync(c, tx, proposal.Id, LeadProposalStates.Stale, LeadProposalActors.System, stale).ConfigureAwait(false);
                        changed = true;
                        if (proposal.State == LeadProposalStates.WaitingSafePoint)
                        {
                            cancelWait = true;
                        }
                    }

                    continue;
                }

                if (proposal.State == LeadProposalStates.Pending && proposal.Expires_At <= now)
                {
                    var updated = await c.ExecuteAsync(new CommandDefinition(
                        "UPDATE lead_proposals SET state = @state, problem = @problem WHERE id = @id AND state = 'pending'", new
                        {
                            id = proposal.Id,
                            state = LeadProposalStates.Expired,
                            problem = "This proposal expired before you approved it. Ask the Lead again if you still want it.",
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                    if (updated == 1)
                    {
                        await AddEventAsync(c, tx, proposal.Id, LeadProposalStates.Expired, LeadProposalActors.System, "The proposal expired.").ConfigureAwait(false);
                        changed = true;
                    }
                }
            }

            if (changed)
            {
                await AnnounceAsync(c, tx, ticketId).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);

        if (changed)
        {
            outbox.Notify();
        }

        if (cancelWait)
        {
            await writer.CancelSafePointWaitAsync(ticketId).ConfigureAwait(false);
        }
    }

    // ================================================================ user decisions

    public async Task<LeadChatDto> DecideProposalAsync(string ticketId, string proposalId, string action, string? contentHash, CancellationToken ct = default)
    {
        if (action is not ("approve" or "reject" or "retry"))
        {
            throw new WorkflowException("unknown_action", "Choose approve, reject or retry.");
        }

        if (string.IsNullOrWhiteSpace(contentHash))
        {
            throw new WorkflowException("invalid", "Provide the proposal content hash.");
        }

        var startApply = false;
        using var gateReference = _gates.Rent(ticketId);
        var gate = gateReference.Value;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await RefreshProposalsAsync(ticketId, includeWaiting: false, ct).ConfigureAwait(false);
            var proposal = await ReadProposalAsync(ticketId, proposalId, ct).ConfigureAwait(false)
                ?? throw new WorkflowException("not_found", "Proposal not found.");

            if (!string.Equals(proposal.Content_Hash, contentHash, StringComparison.Ordinal))
            {
                throw new WorkflowException("proposal_changed", "This proposal does not match the content you saw. Review it again.");
            }

            switch (action)
            {
                case "reject":
                    await RejectProposalAsync(proposal, ct).ConfigureAwait(false);
                    break;
                case "approve":
                    startApply = await ApproveProposalAsync(proposal, ct).ConfigureAwait(false);
                    break;
                case "retry":
                    startApply = await RetryProposalAsync(proposal, ct).ConfigureAwait(false);
                    break;
            }
        }
        finally
        {
            gate.Release();
        }

        if (startApply)
        {
            Work(() => ApplyProposalAtSafePointAsync(ticketId, proposalId, contentHash!));
        }

        return await GetAsync(ticketId, ct).ConfigureAwait(false);
    }

    private async Task RejectProposalAsync(ProposalRow proposal, CancellationToken ct)
    {
        switch (proposal.State)
        {
            case LeadProposalStates.Rejected:
                return;
            case LeadProposalStates.Applied:
                throw new WorkflowException("proposal_applied", "This proposal was already applied.");
            case LeadProposalStates.Expired:
                throw new WorkflowException("proposal_expired", "This proposal has expired.");
            case LeadProposalStates.Stale:
                throw new WorkflowException("proposal_stale", proposal.Problem ?? "This proposal is out of date.");
            case LeadProposalStates.Pending:
                await db.WriteAsync(async (c, tx) =>
                {
                    var updated = await c.ExecuteAsync(new CommandDefinition(
                        """
                        UPDATE lead_proposals SET state = 'rejected', problem = NULL, decided_by = 'user', decided_at = @now
                        WHERE id = @id AND state = 'pending'
                        """, new
                        {
                            id = proposal.Id,
                            now = Now(),
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                    if (updated == 1)
                    {
                        await AddEventAsync(c, tx, proposal.Id, LeadProposalStates.Rejected, LeadProposalActors.User).ConfigureAwait(false);
                        await AnnounceAsync(c, tx, proposal.Ticket_Id).ConfigureAwait(false);
                    }
                }, ct).ConfigureAwait(false);
                outbox.Notify();
                return;
            default:
                throw new WorkflowException("proposal_decided", "This proposal was already approved.");
        }
    }

    private async Task<bool> ApproveProposalAsync(ProposalRow proposal, CancellationToken ct)
    {
        switch (proposal.State)
        {
            case LeadProposalStates.Rejected:
                throw new WorkflowException("proposal_rejected", "This proposal was rejected. Ask the Lead again if you changed your mind.");
            case LeadProposalStates.Expired:
                throw new WorkflowException("proposal_expired", proposal.Problem ?? "This proposal has expired.");
            case LeadProposalStates.Stale:
                throw new WorkflowException("proposal_stale", proposal.Problem ?? "This proposal is out of date.");
            case LeadProposalStates.Approved:
            case LeadProposalStates.WaitingSafePoint:
            case LeadProposalStates.Applied:
            case LeadProposalStates.Failed:
                // Idempotent: approving again never retries a failed proposal and never starts a second apply.
                return false;
            case LeadProposalStates.Pending:
                break;
            default:
                return false;
        }

        var now = Now();
        if (proposal.Expires_At <= now)
        {
            await MarkTerminalAsync(proposal.Id, proposal.Ticket_Id, LeadProposalStates.Expired,
                "This proposal expired before you approved it. Ask the Lead again if you still want it.", ct).ConfigureAwait(false);
            throw new WorkflowException("proposal_expired", "This proposal has expired.");
        }

        var started = false;
        string? staleError = null;
        await db.WriteAsync(async (c, tx) =>
        {
            var stale = await StaleReasonAsync(c, tx, proposal.Basis, ct).ConfigureAwait(false);
            if (stale is not null)
            {
                if (await c.ExecuteAsync(new CommandDefinition(
                    "UPDATE lead_proposals SET state = 'stale', problem = @problem WHERE id = @id AND state = 'pending'", new
                    {
                        id = proposal.Id,
                        problem = redactor.Redact(stale),
                    }, tx, cancellationToken: ct)).ConfigureAwait(false) == 1)
                {
                    await AddEventAsync(c, tx, proposal.Id, LeadProposalStates.Stale, LeadProposalActors.System, stale).ConfigureAwait(false);
                    await AnnounceAsync(c, tx, proposal.Ticket_Id).ConfigureAwait(false);
                }

                staleError = stale;
                return;
            }

            var applying = await c.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS(SELECT 1 FROM lead_proposals WHERE ticket_id = @ticketId AND state = 'waitingSafePoint')", new
                {
                    ticketId = proposal.Ticket_Id,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (applying)
            {
                throw new WorkflowException("proposal_busy", "Another approved change is already waiting for a safe point.");
            }

            var updated = await c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE lead_proposals SET state = 'waitingSafePoint', problem = NULL, decided_by = 'user', decided_at = @now
                WHERE id = @id AND state = 'pending' AND content_hash = @hash
                """, new
                {
                    id = proposal.Id,
                    hash = proposal.Content_Hash,
                    now,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (updated == 1)
            {
                await AddEventAsync(c, tx, proposal.Id, LeadProposalStates.Approved, LeadProposalActors.User).ConfigureAwait(false);
                await AddEventAsync(c, tx, proposal.Id, LeadProposalStates.WaitingSafePoint, LeadProposalActors.System).ConfigureAwait(false);
                await AnnounceAsync(c, tx, proposal.Ticket_Id).ConfigureAwait(false);
                started = true;
            }
        }, ct).ConfigureAwait(false);
        if (staleError is not null)
        {
            outbox.Notify();
            throw new WorkflowException("proposal_stale", staleError);
        }

        if (started)
        {
            outbox.Notify();
        }

        return started;
    }

    private async Task<bool> RetryProposalAsync(ProposalRow proposal, CancellationToken ct)
    {
        switch (proposal.State)
        {
            case LeadProposalStates.Rejected:
                throw new WorkflowException("proposal_rejected", "This proposal was rejected.");
            case LeadProposalStates.Expired:
                throw new WorkflowException("proposal_expired", proposal.Problem ?? "This proposal has expired.");
            case LeadProposalStates.Stale:
                throw new WorkflowException("proposal_stale", proposal.Problem ?? "This proposal is out of date.");
            case LeadProposalStates.Pending:
                throw new WorkflowException("proposal_not_approved", "Approve this proposal first.");
            case LeadProposalStates.WaitingSafePoint:
            case LeadProposalStates.Applied:
                return false;
            case LeadProposalStates.Approved:
            case LeadProposalStates.Failed:
                break;
            default:
                return false;
        }

        var now = Now();
        if (proposal.Expires_At <= now)
        {
            await MarkTerminalAsync(proposal.Id, proposal.Ticket_Id, LeadProposalStates.Expired,
                "This proposal expired before it could be applied. Ask the Lead again if you still want it.", ct).ConfigureAwait(false);
            throw new WorkflowException("proposal_expired", "This proposal has expired.");
        }

        var started = false;
        string? staleError = null;
        await db.WriteAsync(async (c, tx) =>
        {
            var stale = await StaleReasonAsync(c, tx, proposal.Basis, ct).ConfigureAwait(false);
            if (stale is not null)
            {
                if (await c.ExecuteAsync(new CommandDefinition(
                    "UPDATE lead_proposals SET state = 'stale', problem = @problem WHERE id = @id AND state IN ('approved', 'failed')", new
                    {
                        id = proposal.Id,
                        problem = redactor.Redact(stale),
                    }, tx, cancellationToken: ct)).ConfigureAwait(false) == 1)
                {
                    await AddEventAsync(c, tx, proposal.Id, LeadProposalStates.Stale, LeadProposalActors.System, stale).ConfigureAwait(false);
                    await AnnounceAsync(c, tx, proposal.Ticket_Id).ConfigureAwait(false);
                }

                staleError = stale;
                return;
            }

            var applying = await c.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS(SELECT 1 FROM lead_proposals WHERE ticket_id = @ticketId AND state = 'waitingSafePoint')", new
                {
                    ticketId = proposal.Ticket_Id,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (applying)
            {
                throw new WorkflowException("proposal_busy", "Another approved change is already waiting for a safe point.");
            }

            var updated = await c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE lead_proposals SET state = 'waitingSafePoint', problem = NULL
                WHERE id = @id AND state IN ('approved', 'failed') AND content_hash = @hash
                """, new
                {
                    id = proposal.Id,
                    hash = proposal.Content_Hash,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (updated == 1)
            {
                await AddEventAsync(c, tx, proposal.Id, LeadProposalStates.WaitingSafePoint, LeadProposalActors.System, "Retrying.").ConfigureAwait(false);
                await AnnounceAsync(c, tx, proposal.Ticket_Id).ConfigureAwait(false);
                started = true;
            }
        }, ct).ConfigureAwait(false);
        if (staleError is not null)
        {
            outbox.Notify();
            throw new WorkflowException("proposal_stale", staleError);
        }

        if (started)
        {
            outbox.Notify();
        }

        return started;
    }

    private async Task MarkTerminalAsync(string proposalId, string ticketId, string state, string problem, CancellationToken ct)
    {
        await db.WriteAsync(async (c, tx) =>
        {
            var updated = await c.ExecuteAsync(new CommandDefinition(
                "UPDATE lead_proposals SET state = @state, problem = @problem WHERE id = @id AND state IN ('pending', 'approved', 'failed')", new
                {
                    id = proposalId,
                    state,
                    problem = redactor.Redact(problem),
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (updated == 1)
            {
                await AddEventAsync(c, tx, proposalId, state, LeadProposalActors.System, problem).ConfigureAwait(false);
                await AnnounceAsync(c, tx, ticketId).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
        outbox.Notify();
    }

    // ================================================================ safe-point apply

    private async Task ApplyProposalAtSafePointAsync(string ticketId, string proposalId, string contentHash)
    {
        var outcome = await writer.RunAtSafePointAsync(
            ticketId,
            "proposal:" + proposalId,
            ct => ApplyProposalNowAsync(ticketId, proposalId, contentHash, ct),
            _life.Token).ConfigureAwait(false);
        if (outcome.Applied)
        {
            return;
        }

        // A proposal that expired or became stale at the safe point already has its final state, and the update leaves it alone.
        var nextState = outcome.Stopping ? LeadProposalStates.Approved : LeadProposalStates.Failed;
        var problem = outcome.Problem ?? "The proposal could not be applied.";
        await db.WriteAsync(async (c, tx) =>
        {
            var updated = await c.ExecuteAsync(new CommandDefinition(
                "UPDATE lead_proposals SET state = @state, problem = @problem WHERE id = @id AND state = 'waitingSafePoint'", new
                {
                    id = proposalId,
                    state = nextState,
                    problem = redactor.Redact(problem),
                }, tx)).ConfigureAwait(false);
            if (updated == 1)
            {
                if (!outcome.Stopping)
                {
                    await AddEventAsync(c, tx, proposalId, LeadProposalStates.Failed, LeadProposalActors.System, problem).ConfigureAwait(false);
                }

                await AnnounceAsync(c, tx, ticketId).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
        outbox.Notify();
    }

    /// <summary>True only when the change was applied and the workflow runs again.</summary>
    internal async Task<bool> ApplyProposalNowAsync(string ticketId, string proposalId, string contentHash, CancellationToken ct)
    {
        var proposal = await ReadProposalAsync(ticketId, proposalId, ct).ConfigureAwait(false);
        if (proposal is null || proposal.State != LeadProposalStates.WaitingSafePoint)
        {
            return false;
        }

        if (!string.Equals(proposal.Content_Hash, contentHash, StringComparison.Ordinal))
        {
            throw new WorkflowException("proposal_changed", "The proposal changed before it could be applied.");
        }

        var basis = proposal.Basis;
        var scope = proposal.Kind == LeadProposalKinds.Scope;
        var applied = false;
        string? rejectedState = null;
        string? rejectedProblem = null;
        try
        {
            await engine.ExecuteAsync(
                ticketId,
                new ReworkCommand(scope, proposal.Instructions),
                "leadProposal",
                "user",
                before: async (c, tx, _) =>
                {
                    var current = await c.QueryFirstOrDefaultAsync<ProposalRow>(new CommandDefinition(
                        $"SELECT {ProposalColumns} FROM lead_proposals WHERE id = @id AND ticket_id = @ticketId", new
                        {
                            id = proposalId,
                            ticketId,
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                    if (current is null || current.State != LeadProposalStates.WaitingSafePoint || current.Content_Hash != contentHash)
                    {
                        throw new WorkflowException("proposal_changed", "The proposal is no longer waiting to be applied.");
                    }

                    if (current.Expires_At <= Now())
                    {
                        rejectedState = LeadProposalStates.Expired;
                        rejectedProblem = "This proposal expired before it could be applied.";
                        throw new WorkflowException("proposal_expired", rejectedProblem);
                    }

                    if (await StaleReasonAsync(c, tx, basis, ct).ConfigureAwait(false) is { } stale)
                    {
                        rejectedState = LeadProposalStates.Stale;
                        rejectedProblem = stale;
                        throw new WorkflowException("proposal_stale", stale);
                    }
                },
                ct: ct,
                afterDecide: async (c, tx, _, decision) =>
                {
                    var updated = await c.ExecuteAsync(new CommandDefinition(
                        """
                        UPDATE lead_proposals SET state = 'applied', problem = NULL, applied_at = @now, applied_revision = @revision
                        WHERE id = @id AND state = 'waitingSafePoint' AND content_hash = @hash
                        """, new
                        {
                            id = proposalId,
                            hash = contentHash,
                            revision = decision.State.Revision,
                            now = Now(),
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                    if (updated != 1)
                    {
                        return false;
                    }

                    await AddEventAsync(c, tx, proposalId, LeadProposalStates.Applied, LeadProposalActors.System, $"Revision {decision.State.Revision}.").ConfigureAwait(false);
                    await AnnounceAsync(c, tx, ticketId).ConfigureAwait(false);
                    applied = true;
                    return true;
                },
                // The step of this change starts right after the commit. It must not see the pause that made room for it.
                afterCommit: () => engine.EndPause(ticketId)).ConfigureAwait(false);
        }
        catch (WorkflowException) when (rejectedState is not null && rejectedProblem is not null)
        {
            await db.WriteAsync(async (c, tx) =>
            {
                if (await c.ExecuteAsync(new CommandDefinition(
                    "UPDATE lead_proposals SET state = @state, problem = @problem WHERE id = @id AND state = 'waitingSafePoint'", new
                    {
                        id = proposalId,
                        state = rejectedState,
                        problem = redactor.Redact(rejectedProblem),
                    }, tx, cancellationToken: ct)).ConfigureAwait(false) == 1)
                {
                    await AddEventAsync(c, tx, proposalId, rejectedState, LeadProposalActors.System, rejectedProblem).ConfigureAwait(false);
                    await AnnounceAsync(c, tx, ticketId).ConfigureAwait(false);
                }
            }, ct).ConfigureAwait(false);
            outbox.Notify();
            return false;
        }

        outbox.Notify();
        return applied;
    }
}
