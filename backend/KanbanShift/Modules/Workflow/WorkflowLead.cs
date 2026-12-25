using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow.Context;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.Team;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow;

/// <summary>
/// D39: the one Lead of a ticket. The user can change its provider, model and effort at any time. A change is pending until the first turn with it
/// works; when that turn fails, the Lead goes back to what worked before, and the user is told. Nothing here picks a model by itself.
/// </summary>
internal sealed partial class WorkflowEngine
{
    private sealed record LeadSwitchRow(string Id, string From_Json, string To_Json, string Status, string? Detail, string? Busy_With, long Created_At,
        long? Settled_At)
    {
        public AgentChoiceDto From => JsonSerializer.Deserialize<AgentChoiceDto>(From_Json, EventEnvelope.Json)!;

        public AgentChoiceDto To => JsonSerializer.Deserialize<AgentChoiceDto>(To_Json, EventEnvelope.Json)!;
    }

    private const string SwitchColumns = "id, from_json, to_json, status, detail, busy_with, created_at, settled_at";

    /// <summary>Changes the Lead for its next turn. A turn or step that runs keeps what it started with; workers and the reviewer are not touched.</summary>
    public async Task<WorkflowDto> SwitchLeadAsync(string ticketId, AgentChoiceDto choice, CancellationToken ct = default)
    {
        var next = TeamSettings.Agent(choice, "The Lead", write: true, agentLauncher.CapabilitiesOf);
        if (await agentChoices.ProblemAsync(next, write: true, ct: ct).ConfigureAwait(false) is { } problem)
        {
            throw new WorkflowException("agent_unavailable", problem + " The Lead was not changed.");
        }

        using var gateReference = _locks.Rent(ticketId);
        var gate = gateReference.Value;
        await RequestTiming.WaitForLockAsync(gate, ct).ConfigureAwait(false);
        try
        {
            // Only a chat follows the change while it is open. A step ends with the agent it started with.
            var chat = (await sessions.ListForTicketAsync(ticketId, ct).ConfigureAwait(false)).FirstOrDefault(s => s.WorkflowStep is null && IsOpen(s.Status));
            var changed = await db.WriteAsync(async (c, tx) =>
            {
                var row = await ReadConfiguredAsync(c, tx, ticketId, ct).ConfigureAwait(false);
                var current = StepAgent(row, Column.Implement)!;
                if (current == next)
                {
                    return false;
                }

                // A change that no turn has used yet was never proven, so the new one still goes back to what worked before it.
                var pending = await PendingSwitchAsync(c, tx, ticketId).ConfigureAwait(false);
                var from = pending?.From ?? current;
                if (pending is not null)
                {
                    await SettleSwitchAsync(c, tx, pending.Id, "replaced", null).ConfigureAwait(false);
                }

                await SaveLeadAsync(c, tx, row, next).ConfigureAwait(false);
                if (from != next)
                {
                    await c.ExecuteAsync(new CommandDefinition(
                        """
                        INSERT INTO lead_switches(id, ticket_id, from_json, to_json, status, busy_with, created_at)
                        VALUES (@id, @ticketId, @from, @to, 'pending', @busy, @now)
                        """, new
                        {
                            id = Ulid.NewUlid(time.GetUtcNow()),
                            ticketId,
                            from = JsonSerializer.Serialize(from, EventEnvelope.Json),
                            to = JsonSerializer.Serialize(next, EventEnvelope.Json),
                            busy = chat is { Status: not SessionStatus.Idle } ? chat.Id : null,
                            now = Now(),
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                }

                return true;
            }, ct).ConfigureAwait(false);
            if (changed)
            {
                outbox.Notify();
                await FollowLeadAsync(chat, next, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }

        return (await GetAsync(ticketId, ct).ConfigureAwait(false))!;
    }

    /// <summary>Changes the reviewer, also the one that leads several reviewers. A review that runs keeps the agent it started with, so it has to end first.</summary>
    public async Task<WorkflowDto> ChangeReviewerAsync(string ticketId, AgentChoiceDto choice, CancellationToken ct = default)
    {
        var next = TeamSettings.Agent(choice, "The reviewer", write: false, agentLauncher.CapabilitiesOf);
        if (await agentChoices.ProblemAsync(next, write: false, ct: ct).ConfigureAwait(false) is { } problem)
        {
            throw new WorkflowException("agent_unavailable", problem + " The reviewer was not changed.");
        }

        using var gateReference = _locks.Rent(ticketId);
        var gate = gateReference.Value;
        await RequestTiming.WaitForLockAsync(gate, ct).ConfigureAwait(false);
        try
        {
            await db.WriteAsync(async (c, tx) =>
            {
                var row = await ReadConfiguredAsync(c, tx, ticketId, ct).ConfigureAwait(false);
                if (row is { Substate: "running", Col: "codeReview" })
                {
                    throw new WorkflowException("step_running", "Code Review is running. Change the reviewer when it has finished, or stop it first.");
                }

                await SaveReviewerAsync(c, tx, ticketId, next, chosen: true).ConfigureAwait(false);
                await AnnounceRowAsync(c, tx, row).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
            outbox.Notify();
        }
        finally
        {
            gate.Release();
        }

        return (await GetAsync(ticketId, ct).ConfigureAwait(false))!;
    }

    /// <summary>The Lead for the ticket view: what the next turn uses, and the latest changes.</summary>
    private static async Task<LeadDto?> ReadLeadAsync(SqliteConnection c, Row row, CancellationToken ct)
    {
        if (StepAgent(row, Column.Implement) is not { } selected)
        {
            return null;
        }

        var switches = await c.QueryAsync<LeadSwitchRow>(new CommandDefinition(
            $"SELECT {SwitchColumns} FROM lead_switches WHERE ticket_id = @ticketId ORDER BY created_at DESC, rowid DESC LIMIT 20", new
            {
                ticketId = row.Ticket_Id,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return new LeadDto(selected, [.. switches.Select(s => new LeadSwitchDto(s.Id, s.From, s.To, s.Status, s.Detail, s.Created_At, s.Settled_At))]);
    }

    /// <summary>A turn of this session worked: a pending change to its agent is now proven.</summary>
    internal async Task ConfirmSwitchAsync(string ticketId, string sessionId, AgentChoiceDto? agent = null)
    {
        if (await SwitchOfTurnAsync(ticketId, sessionId, agent).ConfigureAwait(false) is not { } pending)
        {
            return;
        }

        await db.WriteAsync(async (c, tx) =>
        {
            await SettleSwitchAsync(c, tx, pending.Id, "applied", null).ConfigureAwait(false);
            await AnnounceTicketAsync(c, tx, ticketId).ConfigureAwait(false);
        }).ConfigureAwait(false);
        outbox.Notify();
    }

    /// <summary>
    /// A turn of this session failed. When it was the first one after a change, the Lead goes back to the agent from before. Returns what to tell
    /// the user, or null when nothing was undone.
    /// </summary>
    private async Task<string?> UndoSwitchAsync(string ticketId, string sessionId, string? reason, AgentChoiceDto? agent = null) =>
        await SwitchOfTurnAsync(ticketId, sessionId, agent).ConfigureAwait(false) is { } pending
            ? await UndoSwitchAsync(ticketId, pending, reason).ConfigureAwait(false)
            : null;

    /// <summary>The same for an agent that could not even start.</summary>
    internal async Task<string?> UndoSwitchAsync(string ticketId, AgentChoiceDto agent, string? reason)
    {
        await using var c = await db.OpenReadAsync().ConfigureAwait(false);
        return await PendingSwitchAsync(c, null, ticketId).ConfigureAwait(false) is { } pending && pending.To == agent
            ? await UndoSwitchAsync(ticketId, pending, reason).ConfigureAwait(false)
            : null;
    }

    private async Task<string?> UndoSwitchAsync(string ticketId, LeadSwitchRow pending, string? reason)
    {
        var undone = await db.WriteAsync(async (c, tx) =>
        {
            // The user can have chosen another agent in the meantime. That choice stays.
            if (await PendingSwitchAsync(c, tx, ticketId).ConfigureAwait(false) is not { } current || current.Id != pending.Id)
            {
                return false;
            }

            var row = await ReadConfiguredAsync(c, tx, ticketId, default).ConfigureAwait(false);
            await SettleSwitchAsync(c, tx, pending.Id, "failed", reason).ConfigureAwait(false);
            await SaveLeadAsync(c, tx, row, pending.From).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
        if (!undone)
        {
            return null;
        }

        outbox.Notify();
        log.LogInformation("The Lead of ticket {Ticket} went back to {Provider} because its new agent failed.", ticketId, pending.From.Provider);
        return $"The Lead could not work with {Name(pending.To)} and is back on {Name(pending.From)}. {reason}".TrimEnd();
    }

    /// <summary>
    /// The end of a chat turn. The turn that ran while the user changed the Lead says nothing about the new agent, and a chat with the old provider
    /// closes after it, so that the next message starts one with the new provider.
    /// </summary>
    private async Task OnChatTurnAsync(string ticketId, string sessionId, bool ok, string? reason, CancellationToken ct)
    {
        LeadSwitchRow? pending;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            pending = await PendingSwitchAsync(c, null, ticketId).ConfigureAwait(false);
        }

        if (pending is null)
        {
            return;
        }

        if (pending.Busy_With == sessionId)
        {
            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("UPDATE lead_switches SET busy_with = NULL WHERE id = @id", new
            {
                id = pending.Id,
            }, tx)), ct).ConfigureAwait(false);
            if (await sessions.GetAsync(sessionId, ct).ConfigureAwait(false) is { } session
                && (session.Provider != pending.To.Provider || session.ProfileId != pending.To.ProfileId))
            {
                await EndSessionQuietlyAsync(sessionId, SessionStatus.Completed, "lead_switched").ConfigureAwait(false);
            }

            return;
        }

        if (ok)
        {
            await ConfirmSwitchAsync(ticketId, sessionId).ConfigureAwait(false);
        }
        else
        {
            await UndoSwitchAsync(ticketId, sessionId, reason).ConfigureAwait(false);
        }
    }

    // ================================================================ shared context (D40)

    public async Task<IReadOnlyList<ContextEntryDto>> GetSharedContextAsync(string ticketId, CancellationToken ct = default)
    {
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false);
        return ticket is null ? [] : await sharedContext.ReadAsync(ticketId, ticket.Version, ct).ConfigureAwait(false);
    }

    internal async Task<string?> SharedSectionAsync(string ticketId, int ticketVersion) =>
        SharedContext.Section(await sharedContext.ReadAsync(ticketId, ticketVersion).ConfigureAwait(false), rulesOnly: false);

    private async Task SaveHandoffAsync(StepRow run, JsonNode? output)
    {
        if (output?["handoff"] is null)
        {
            return;
        }

        if (AgentHandoff.Parse(output) is not { } handoff)
        {
            log.LogWarning("The handoff of step run {Run} has the wrong shape and was left out.", run.Id);
            return;
        }

        await sharedContext.SaveAsync(new SharedContext.Source(run.Ticket_Id, run.Id, (int)run.Revision, (int)run.Ticket_Version, "Lead"), handoff,
            replaceState: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the Lead's conversation is still about this ticket. After a new ticket version it is full of requirements that no longer hold, so the
    /// Lead starts a new one with the current facts.
    /// </summary>
    internal async Task<bool> IsLeadConversationCurrentAsync(StepStart start, string runId)
    {
        await using var c = await db.OpenReadAsync().ConfigureAwait(false);
        var version = await c.ExecuteScalarAsync<long?>(new CommandDefinition(
            """
            SELECT ticket_version FROM step_runs
            WHERE ticket_id = @ticketId AND id <> @runId AND session_id IS NOT NULL AND step IN ('explain', 'plan', 'implement')
            ORDER BY rowid DESC LIMIT 1
            """, new
            {
                ticketId = start.TicketId,
                runId,
            })).ConfigureAwait(false);
        return version is null || version == start.Ticket.Version;
    }

    // ================================================================ helpers

    private static bool IsOpen(SessionStatus status) =>
        status is SessionStatus.Queued or SessionStatus.Starting or SessionStatus.Running or SessionStatus.AwaitingApproval or SessionStatus.Idle;

    private static string Name(AgentChoiceDto agent)
    {
        var provider = agent.Provider switch
        {
            ProviderKind.ClaudeCode => "Claude",
            ProviderKind.Codex => "Codex",
            ProviderKind.GeminiCli => "Gemini",
            _ => agent.Provider.ToString(),
        };
        var details = string.Join(", ", new[] { agent.Model, agent.Effort }.OfType<string>());
        return details.Length == 0 ? provider : $"{provider} ({details})";
    }

    /// <summary>An open chat goes on with the new model, or ends when another provider takes over. Its messages stay in the ticket's history.</summary>
    private async Task FollowLeadAsync(SessionDto? chat, AgentChoiceDto next, CancellationToken ct)
    {
        if (chat is null)
        {
            return;
        }

        if (chat.Provider == next.Provider && chat.ProfileId == next.ProfileId)
        {
            try
            {
                await sessions.UpdateSettingsAsync(chat.Id, new UpdateSessionSettingsRequest(next.Model, next.Effort), ct).ConfigureAwait(false);
            }
            catch (SessionException ex)
            {
                log.LogDebug("The chat {Session} ended before it got the new model: {Code}", chat.Id, ex.Code);
            }
        }
        else if (chat.Status == SessionStatus.Idle)
        {
            await EndSessionQuietlyAsync(chat.Id, SessionStatus.Completed, "lead_switched").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The pending change that a turn of this session used, or null. A step knows the <paramref name="agent"/> it started with. A chat turn that already
    /// ran at the time of the change did not use it; its model says nothing, because a CLI reports the full name of the model that was asked for.
    /// </summary>
    private async Task<LeadSwitchRow?> SwitchOfTurnAsync(string ticketId, string sessionId, AgentChoiceDto? agent)
    {
        await using var c = await db.OpenReadAsync().ConfigureAwait(false);
        if (await PendingSwitchAsync(c, null, ticketId).ConfigureAwait(false) is not { } pending)
        {
            return null;
        }

        if (agent is not null)
        {
            return agent == pending.To ? pending : null;
        }

        if (pending.Busy_With == sessionId || await sessions.GetAsync(sessionId).ConfigureAwait(false) is not { } session)
        {
            return null;
        }

        return session.Provider == pending.To.Provider && session.ProfileId == pending.To.ProfileId ? pending : null;
    }

    /// <summary>Whether the Lead changed after this time, or went back to an earlier agent.</summary>
    private static Task<bool> LeadChangedSinceAsync(SqliteConnection c, string ticketId, long at) =>
        c.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS(SELECT 1 FROM lead_switches WHERE ticket_id = @ticketId AND (created_at >= @at OR (status = 'failed' AND settled_at >= @at)))", new
            {
                ticketId,
                at,
            }));

    private static Task<LeadSwitchRow?> PendingSwitchAsync(SqliteConnection c, SqliteTransaction? tx, string ticketId) =>
        c.QueryFirstOrDefaultAsync<LeadSwitchRow>(new CommandDefinition(
            $"SELECT {SwitchColumns} FROM lead_switches WHERE ticket_id = @ticketId AND status = 'pending'", new
            {
                ticketId,
            }, tx))!;

    private Task<int> SettleSwitchAsync(SqliteConnection c, SqliteTransaction tx, string id, string status, string? detail) =>
        c.ExecuteAsync(new CommandDefinition("UPDATE lead_switches SET status = @status, detail = @detail, busy_with = NULL, settled_at = @now WHERE id = @id",
            new
            {
                id,
                status,
                detail,
                now = Now(),
            }, tx));

    /// <summary>Stores the Lead. A reviewer that only followed the Lead becomes its own choice first, so that Code Review stays as it is.</summary>
    private async Task SaveLeadAsync(SqliteConnection c, SqliteTransaction tx, Row row, AgentChoiceDto lead)
    {
        if (row.Review_Provider is null)
        {
            await SaveReviewerAsync(c, tx, row.Ticket_Id, StepAgent(row, Column.CodeReview)!, chosen: false).ConfigureAwait(false);
        }

        await c.ExecuteAsync(new CommandDefinition(
            """
            UPDATE ticket_workflow SET code_provider = @provider, code_profile_id = @ProfileId, code_model = @Model, code_effort = @Effort, updated_at = @now
            WHERE ticket_id = @ticketId
            """, new
            {
                ticketId = row.Ticket_Id,
                provider = KindDb(lead.Provider),
                lead.ProfileId,
                lead.Model,
                lead.Effort,
                now = Now(),
            }, tx)).ConfigureAwait(false);
        await AnnounceRowAsync(c, tx, row).ConfigureAwait(false);
    }

    /// <param name="chosen">The user picked another reviewer, so the next review starts a new session. Else it is the same agent, only written out.</param>
    private Task<int> SaveReviewerAsync(SqliteConnection c, SqliteTransaction tx, string ticketId, AgentChoiceDto reviewer, bool chosen) =>
        c.ExecuteAsync(new CommandDefinition(
            """
            UPDATE ticket_workflow SET review_provider = @provider, review_profile_id = @ProfileId, review_model = @Model, review_effort = @Effort,
                reviewer_changed_at = COALESCE(@changedAt, reviewer_changed_at), updated_at = @now
            WHERE ticket_id = @ticketId
            """, new
            {
                ticketId,
                provider = KindDb(reviewer.Provider),
                reviewer.ProfileId,
                reviewer.Model,
                reviewer.Effort,
                changedAt = chosen ? Now() : (long?)null,
                now = Now(),
            }, tx));

    private static async Task<Row> ReadConfiguredAsync(SqliteConnection c, SqliteTransaction tx, string ticketId, CancellationToken ct)
    {
        var row = await c.QueryFirstOrDefaultAsync<Row>(new CommandDefinition(
            $"SELECT {Columns} FROM ticket_workflow WHERE ticket_id = @ticketId", new
            {
                ticketId,
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
        return IsPersistedConfigured(row) ? row : throw new WorkflowException("not_started", "Set up this ticket before you change its agents.");
    }

    private async Task AnnounceTicketAsync(SqliteConnection c, SqliteTransaction tx, string ticketId)
    {
        if (await c.QueryFirstOrDefaultAsync<Row>(new CommandDefinition($"SELECT {Columns} FROM ticket_workflow WHERE ticket_id = @ticketId", new
            {
                ticketId,
            }, tx)).ConfigureAwait(false) is { } row)
        {
            await AnnounceRowAsync(c, tx, row).ConfigureAwait(false);
        }
    }

    /// <summary>Tells the app to read the ticket again. The step itself did not change.</summary>
    private Task AnnounceRowAsync(SqliteConnection c, SqliteTransaction tx, Row row) =>
        EventStore.AppendAsync(c, tx, EventEnvelope.Create(WorkflowEvents.Changed, new
        {
            ticketId = row.Ticket_Id,
            column = row.Col,
            substate = row.Substate,
            reason = row.Reason,
            revision = (int)row.Revision,
        }, row.Project_Id, row.Ticket_Id, at: time.GetUtcNow()));
}
