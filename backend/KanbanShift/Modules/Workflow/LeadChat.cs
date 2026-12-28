using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.Team;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow;

/// <summary>
/// D45: the user talks with the Lead of a ticket while its workflow goes on. A question goes to a copy of the Lead's conversation that only reads,
/// one question at a time, and never to a session that already runs.
/// </summary>
internal sealed partial class LeadChat(
    SqliteDatabase db,
    OutboxSignal outbox,
    WorkflowEngine engine,
    WorkspaceWriter writer,
    WorkflowOptions options,
    ISessions sessions,
    ITickets tickets,
    IAgentLauncher launcher,
    SecretRedactor redactor,
    TimeProvider time,
    ILogger<LeadChat> log) : IEventHandler, IHostedService, ITicketRemovalHook, IDisposable
{
    /// <summary>
    /// The step name of the sessions that answer. With a step name and a group, no summary, project memory or conversation search picks up what the
    /// user only asked about.
    /// </summary>
    internal const string StepName = "leadChat";

    private const int MaxText = 20_000;

    private const string MessageColumns = "id, ticket_id, text, state, answer, problem, session_id, first_session_id, continued, agent_json, basis_json, created_at, answered_at";

    private readonly KeyedResources<SemaphoreSlim> _gates = new(() => new SemaphoreSlim(1, 1));
    private readonly ConcurrentDictionary<Task, bool> _work = new();
    private readonly CancellationTokenSource _life = new();

    private sealed record MessageRow(string Id, string Ticket_Id, string Text, string State, string? Answer, string? Problem, string? Session_Id,
        string? First_Session_Id, long Continued, string? Agent_Json, string? Basis_Json, long Created_At, long? Answered_At)
    {
        public LeadMessageDto ToDto(string? proposalId) => new(Id, Text, State, Answer, Problem, proposalId,
            Agent_Json is null ? null : JsonSerializer.Deserialize<AgentChoiceDto>(Agent_Json, EventEnvelope.Json), Created_At, Answered_At);
    }

    // ================================================================ state

    public async Task<LeadChatDto> GetAsync(string ticketId, CancellationToken ct = default)
    {
        var workflow = await engine.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Ticket not found.");
        await RefreshProposalsAsync(ticketId, includeWaiting: false, ct).ConfigureAwait(false);
        var proposals = await ProposalsAsync(ticketId, ct).ConfigureAwait(false);
        var proposalByMessage = proposals.ToDictionary(p => p.MessageId, p => p.Id, StringComparer.Ordinal);
        var messages = await MessagesAsync(ticketId, proposalByMessage, ct).ConfigureAwait(false);
        return new LeadChatDto(ticketId, workflow.Lead?.Selected, workflow.Column, workflow.Substate, workflow.Reason, workflow.Revision, Workers(workflow),
            messages, proposals);
    }

    private static List<LeadChatWorkerDto> Workers(WorkflowDto workflow) =>
        [.. (workflow.TeamRun?.Agents ?? [])
            .Where(a => a.Role is StepAgentRoles.Worker or StepAgentRoles.Reviewer)
            .GroupBy(a => (a.Role, a.Position))
            .Select(g => g.MaxBy(a => a.Attempt)!)
            .OrderBy(a => a.Position)
            .Select(a => new LeadChatWorkerDto(a.Id, a.Role, a.Label, a.Status, a.Title))];

    private async Task<List<LeadMessageDto>> MessagesAsync(string ticketId, IReadOnlyDictionary<string, string>? proposalByMessage, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return [.. (await c.QueryAsync<MessageRow>(new CommandDefinition(
            $"SELECT {MessageColumns} FROM lead_messages WHERE ticket_id = @ticketId ORDER BY created_at, rowid", new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false)).Select(m => m.ToDto(proposalByMessage?.GetValueOrDefault(m.Id)))];
    }

    private async Task AnnounceAsync(SqliteConnection c, SqliteTransaction tx, string ticketId)
    {
        var projectId = await c.ExecuteScalarAsync<string?>("SELECT project_id FROM ticket_workflow WHERE ticket_id = @ticketId", new
        {
            ticketId,
        }, tx).ConfigureAwait(false);
        await EventStore.AppendAsync(c, tx, EventEnvelope.Create(WorkflowEvents.LeadChatChanged, new
        {
            ticketId,
        }, projectId, ticketId, at: time.GetUtcNow())).ConfigureAwait(false);
    }

    // ================================================================ questions

    /// <param name="requestId">Chosen by the client: a request that is sent again after a lost response asks nothing twice.</param>
    public async Task<LeadChatDto> AskAsync(string ticketId, string text, string? requestId, CancellationToken ct = default)
    {
        text = redactor.Redact(text.Trim());
        if (text.Length is 0 or > MaxText || requestId is { Length: 0 or > 100 })
        {
            throw new WorkflowException("invalid_message", "Write a message first (at most 20,000 characters).");
        }

        _ = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Ticket not found.");
        if (await engine.ReadRowAsync(ticketId, ct).ConfigureAwait(false) is not { Col: not "backlog" } row || !WorkflowEngine.IsPersistedConfigured(row))
        {
            throw new WorkflowException("not_started", "Start this ticket first. It has no Lead yet.");
        }

        await db.WriteAsync(async (c, tx) =>
        {
            var added = await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO lead_messages(id, ticket_id, request_id, text, state, created_at) VALUES (@id, @ticketId, @requestId, @text, 'waiting', @now)
                ON CONFLICT DO NOTHING
                """, new
                {
                    id = Ulid.NewUlid(time.GetUtcNow()),
                    ticketId,
                    requestId,
                    text,
                    now = Now(),
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (added > 0)
            {
                await AnnounceAsync(c, tx, ticketId).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
        outbox.Notify();
        Work(() => AnswerNextAsync(ticketId));
        return await GetAsync(ticketId, ct).ConfigureAwait(false);
    }

    /// <summary>Asks a question again that got no answer. Only the user does that.</summary>
    public async Task<LeadChatDto> RetryMessageAsync(string ticketId, string messageId, CancellationToken ct = default)
    {
        await db.WriteAsync(async (c, tx) =>
        {
            var state = await c.ExecuteScalarAsync<string?>(new CommandDefinition("SELECT state FROM lead_messages WHERE id = @messageId AND ticket_id = @ticketId", new
            {
                messageId,
                ticketId,
            }, tx, cancellationToken: ct)).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Message not found.");
            if (state is LeadMessageStates.Failed or LeadMessageStates.Interrupted)
            {
                await SetAsync(c, tx, messageId, state, LeadMessageStates.Waiting, null).ConfigureAwait(false);
                await AnnounceAsync(c, tx, ticketId).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
        outbox.Notify();
        Work(() => AnswerNextAsync(ticketId));
        return await GetAsync(ticketId, ct).ConfigureAwait(false);
    }

    /// <summary>Gives the oldest waiting question to the Lead, when it answers no other one.</summary>
    private async Task AnswerNextAsync(string ticketId)
    {
        using var gateReference = _gates.Rent(ticketId);
        var gate = gateReference.Value;
        await gate.WaitAsync(_life.Token).ConfigureAwait(false);
        try
        {
            MessageRow? next;
            await using (var c = await db.OpenReadAsync(_life.Token).ConfigureAwait(false))
            {
                next = await c.QueryFirstOrDefaultAsync<MessageRow>(
                    $"""
                    SELECT {MessageColumns} FROM lead_messages WHERE ticket_id = @ticketId AND state = 'waiting'
                        AND NOT EXISTS (SELECT 1 FROM lead_messages WHERE ticket_id = @ticketId AND state = 'answering')
                    ORDER BY created_at, rowid LIMIT 1
                    """, new
                    {
                        ticketId,
                    }).ConfigureAwait(false);
            }

            if (next is not null)
            {
                await StartAnswerAsync(next).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task StartAnswerAsync(MessageRow message)
    {
        var ticketId = message.Ticket_Id;
        var ct = _life.Token;
        if (await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) is not { } ticket
            || await engine.GetAsync(ticketId, ct).ConfigureAwait(false) is not { Lead.Selected: { } lead, WorkspacePath: { } workspace } workflow)
        {
            await SettleAsync(message, LeadMessageStates.Failed, "The ticket has no Lead now.").ConfigureAwait(false);
            return;
        }

        if (await engine.QuotaLimitAsync(lead.Provider, lead.ProfileId).ConfigureAwait(false) is { } limit)
        {
            await SettleAsync(message, LeadMessageStates.Failed, limit).ConfigureAwait(false);
            return;
        }

        // A copy needs a CLI that can fork. A conversation that the CLI lost is not tried twice.
        var conversation = launcher.CapabilitiesOf(lead.Provider).Fork && message.First_Session_Id is null
            ? await sessions.FindLeadConversationAsync(ticketId, lead.Provider, lead.ProfileId, lead.Model, workspace, ct).ConfigureAwait(false)
            : null;
        var brief = LeadChatBrief.Build(ticket, workflow, Workers(workflow), await MessagesAsync(ticketId, null, ct).ConfigureAwait(false));
        var basis = await CaptureBasisAsync(ticketId, workflow, ct).ConfigureAwait(false);
        var basisJson = JsonSerializer.Serialize(basis, EventEnvelope.Json);

        // Stored before the start, so that no event of the session comes too early.
        var sessionId = Ulid.NewUlid(time.GetUtcNow());
        await db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(
                """
                UPDATE lead_messages SET state = 'answering', problem = NULL, session_id = @sessionId, continued = @continued, agent_json = @agent, basis_json = @basis
                WHERE id = @id AND state = 'waiting'
                """, new
                {
                    id = message.Id,
                    sessionId,
                    continued = conversation is null ? 0 : 1,
                    agent = JsonSerializer.Serialize(lead, EventEnvelope.Json),
                    basis = basisJson,
                }, tx).ConfigureAwait(false);
            await AnnounceAsync(c, tx, ticketId).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        outbox.Notify();
        try
        {
            await sessions.StartAsync(new StartSessionRequest(ticketId, lead.Provider, AgentMode.Ask, message.Text, lead.ProfileId, lead.Model)
            {
                SessionId = sessionId,
                WorkspacePath = workspace,
                WorkflowStep = StepName,
                StepGroup = message.Id,
                AgentRole = AgentRoles.Reader,
                AgentLabel = "Lead (side chat)",
                Effort = lead.Effort,
                SystemPrompt = brief,
                OutputJsonSchema = LeadChatBrief.Schema,
                ApprovalMode = ApprovalMode.ReadOnly,
                ResumeCliSessionId = conversation?.CliSessionId,
            }, ct).ConfigureAwait(false);
        }
        catch (SessionException ex)
        {
            // The user's own chat keeps the ticket. The question goes on when that session ends.
            await SettleAsync(message with { Session_Id = sessionId }, ex.Code == "ticket_busy" ? LeadMessageStates.Waiting : LeadMessageStates.Failed, ex.Message)
                .ConfigureAwait(false);
        }
    }

    // ================================================================ answers

    public bool CanHandle(string eventType) => eventType is SessionEventTypes.TurnCompleted or SessionEventTypes.Changed or WorkflowEvents.Changed;

    public async Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        if (envelope.Type == WorkflowEvents.Changed)
        {
            if (envelope.TicketId is { } workflowTicketId)
            {
                await RefreshProposalsAsync(workflowTicketId, includeWaiting: true, ct).ConfigureAwait(false);
            }

            return;
        }

        if (envelope is not { SessionId: { } sessionId, TicketId: { } ticketId } || JsonNode.Parse(envelope.Payload.GetRawText()) is not JsonObject payload)
        {
            return;
        }

        var status = StepContracts.Str(payload["status"]);
        var ended = envelope.Type == SessionEventTypes.Changed;
        if (ended && status is not ("completed" or "failed" or "cancelled" or "interrupted"))
        {
            return;
        }

        if (await AnsweringAsync(sessionId, ct).ConfigureAwait(false) is { } message)
        {
            if (ended)
            {
                await OnLostAsync(message, StepContracts.Str(payload["code"]), StepContracts.Str(payload["detail"])).ConfigureAwait(false);
            }
            else
            {
                await OnTurnAsync(message, status, payload).ConfigureAwait(false);
            }
        }

        if (ended)
        {
            Work(() => AnswerNextAsync(ticketId));
        }
    }

    private async Task<MessageRow?> AnsweringAsync(string sessionId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QueryFirstOrDefaultAsync<MessageRow>(new CommandDefinition(
            $"SELECT {MessageColumns} FROM lead_messages WHERE session_id = @sessionId AND state = 'answering'", new
            {
                sessionId,
            }, cancellationToken: ct)).ConfigureAwait(false);
    }

    private async Task OnTurnAsync(MessageRow message, string? status, JsonObject payload)
    {
        var code = StepContracts.Str(payload["code"]);
        if (code == AgentErrorCodes.ResumeNotFound)
        {
            await OnLostAsync(message, code, StepContracts.Str(payload["message"])).ConfigureAwait(false);
            Work(() => engine.EndSessionQuietlyAsync(message.Session_Id!, SessionStatus.Completed, AgentErrorCodes.ResumeNotFound));
            return;
        }

        if (status is not ("completed" or "success" or null) || payload["isError"] is JsonValue error && error.TryGetValue<bool>(out var isError) && isError)
        {
            await SettleAsync(message, LeadMessageStates.Failed, status == "interrupted"
                ? "The answer was stopped."
                : WorkflowEngine.AgentFailure(code, StepContracts.Str(payload["message"])).Detail).ConfigureAwait(false);
        }
        else if (LeadChatBrief.Parse(payload["structured"]) is not { } answer)
        {
            await SettleAsync(message, LeadMessageStates.Failed, "The answer of the Lead did not have the right shape. Ask again.").ConfigureAwait(false);
        }
        else
        {
            await SaveAnswerAsync(message, answer).ConfigureAwait(false);
        }

        // One session answers one question. Closing a CLI can take seconds, and other events must not wait for it.
        Work(() => engine.EndSessionQuietlyAsync(message.Session_Id!, SessionStatus.Completed, "answered"));
    }

    /// <summary>The session ended without an answer. When its CLI could not open the Lead's conversation, a new one gets the question once.</summary>
    private Task OnLostAsync(MessageRow message, string? code, string? detail) =>
        code == AgentErrorCodes.ResumeNotFound && message is { Continued: 1, First_Session_Id: null }
            ? SettleAsync(message, LeadMessageStates.Waiting, null, lostSession: message.Session_Id)
            : SettleAsync(message, LeadMessageStates.Failed, detail ?? "The Lead stopped before it answered.");

    private async Task SaveAnswerAsync(MessageRow message, LeadChatBrief.Answer answer)
    {
        var now = Now();
        LeadProposalBasisDto? basis = null;
        if (answer.Proposal is not null)
        {
            basis = message.Basis_Json is null
                ? (await engine.GetAsync(message.Ticket_Id).ConfigureAwait(false) is { } wf
                    ? await CaptureBasisAsync(message.Ticket_Id, wf, CancellationToken.None).ConfigureAwait(false)
                    : null)
                : JsonSerializer.Deserialize<LeadProposalBasisDto>(message.Basis_Json, EventEnvelope.Json);
        }

        await db.WriteAsync(async (c, tx) =>
        {
            var saved = await c.ExecuteAsync(
                "UPDATE lead_messages SET state = 'answered', answer = @answer, answered_at = @now WHERE id = @id AND state = 'answering' AND session_id = @session", new
                {
                    id = message.Id,
                    session = message.Session_Id,
                    answer = redactor.Redact(answer.Text),
                    now,
                }, tx).ConfigureAwait(false);
            if (saved != 1)
            {
                return;
            }

            if (answer.Proposal is { } raw && basis is not null)
            {
                var proposal = new LeadChatBrief.Proposal(
                    raw.Kind,
                    redactor.Redact(raw.Summary),
                    redactor.Redact(raw.Instructions),
                    redactor.Redact(raw.Impact),
                    redactor.Redact(raw.Unchanged));
                var proposalId = Ulid.NewUlid(time.GetUtcNow());
                var lifetimeMs = Math.Max(0, (long)options.LeadProposalLifetime.TotalMilliseconds);
                var contentHash = ComputeContentHash(proposal, basis);
                await c.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO lead_proposals(
                        id, message_id, ticket_id, kind, summary, instructions, impact, unchanged, basis_json, content_hash, state, created_at, expires_at)
                    VALUES (
                        @id, @messageId, @ticketId, @kind, @summary, @instructions, @impact, @unchanged, @basis, @hash, 'pending', @now, @expiresAt)
                    """, new
                    {
                        id = proposalId,
                        messageId = message.Id,
                        ticketId = message.Ticket_Id,
                        kind = proposal.Kind,
                        summary = proposal.Summary,
                        instructions = proposal.Instructions,
                        impact = proposal.Impact,
                        unchanged = proposal.Unchanged,
                        basis = JsonSerializer.Serialize(basis, EventEnvelope.Json),
                        hash = contentHash,
                        now,
                        expiresAt = now + lifetimeMs,
                    }, tx)).ConfigureAwait(false);
                await AddEventAsync(c, tx, proposalId, "proposed", LeadProposalActors.Lead, proposal.Summary).ConfigureAwait(false);
            }

            await AnnounceAsync(c, tx, message.Ticket_Id).ConfigureAwait(false);
        }).ConfigureAwait(false);
        outbox.Notify();
    }

    private async Task SettleAsync(MessageRow message, string state, string? problem, string? lostSession = null)
    {
        await db.WriteAsync(async (c, tx) =>
        {
            var from = message.Session_Id is null ? LeadMessageStates.Waiting : LeadMessageStates.Answering;
            if (await SetAsync(c, tx, message.Id, from, state, problem, lostSession).ConfigureAwait(false) == 1)
            {
                await AnnounceAsync(c, tx, message.Ticket_Id).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
        outbox.Notify();
    }

    private Task<int> SetAsync(SqliteConnection c, SqliteTransaction tx, string id, string from, string state, string? problem, string? lostSession = null) =>
        c.ExecuteAsync(
            """
            UPDATE lead_messages SET state = @state, problem = @problem, session_id = CASE WHEN @state = 'waiting' THEN NULL ELSE session_id END,
                first_session_id = COALESCE(@lostSession, first_session_id)
            WHERE id = @id AND state = @from
            """, new
            {
                id,
                from,
                state,
                problem = problem is null ? null : redactor.Redact(problem),
                lostSession,
            }, tx);

    // ================================================================ start and stop

    /// <summary>D9: nothing goes on by itself after a restart, so a question without an answer or an unapplied proposal waits for the user.</summary>
    public Task StartAsync(CancellationToken cancellationToken) =>
        db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE lead_messages SET state = 'interrupted', problem = 'KanbanShift was closed before the Lead answered. Ask again when you are ready.'
                WHERE state IN ('waiting', 'answering')
                """, transaction: tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
            await c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE lead_proposals SET state = 'approved', problem = 'KanbanShift was closed before the change could be applied. Retry when you are ready.'
                WHERE state = 'waitingSafePoint'
                """, transaction: tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
        }, cancellationToken);

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _life.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_work.Keys).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            log.LogWarning("The side chat did not stop in time.");
        }
    }

    public async Task OnTicketRemovedAsync(string ticketId, CancellationToken ct = default)
    {
        foreach (var session in await sessions.ListForTicketAsync(ticketId, ct).ConfigureAwait(false))
        {
            if (session.WorkflowStep == StepName)
            {
                await engine.EndSessionQuietlyAsync(session.Id, SessionStatus.Cancelled, "ticket_removed").ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        _life.Dispose();
        _gates.Dispose();
    }

    // ================================================================ helpers

    private void Work(Func<Task> work)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                // The app stops.
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                log.LogError(ex, "The side chat with a Lead failed.");
            }
        }, CancellationToken.None);
        _work[task] = true;
        _ = task.ContinueWith(done => _work.TryRemove(done, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private long Now() => time.GetUtcNow().ToUnixTimeMilliseconds();
}
