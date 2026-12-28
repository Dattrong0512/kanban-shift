using System.Collections.Concurrent;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Realtime;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow;

public sealed record WriterMessageDto(string Id, string Text, long CreatedAt, string? Problem);

/// <param name="Holder">none | workflow | chat</param>
/// <param name="Phase">idle | pausing | paused | waitingForChat</param>
/// <param name="WaitingFor">What still runs while the workflow stops.</param>
/// <param name="Request">The message that waits for the user's choice.</param>
/// <param name="Queued">Messages that go to the chat when the workflow is done.</param>
public sealed record WriterDto(string Holder, string Phase, string? WaitingFor, WriterMessageDto? Request, IReadOnlyList<WriterMessageDto> Queued);

/// <summary>
/// D43: who may write in the workspace of a ticket, the workflow or the chat. The user decides; nothing is cut off, and at no moment do both hold
/// the writer lease (D17). Whether the workflow is paused is its own state, so it survives a restart. A takeover that did not finish does not.
/// </summary>
internal sealed class WorkspaceWriter(
    SqliteDatabase db,
    WorkflowEngine engine,
    ISessions sessions,
    IWorkspaceLeases leases,
    IWorkspaces workspaces,
    ICheckpoints checkpoints,
    ITickets tickets,
    RealtimeBatcher realtime,
    WorkflowOptions options,
    TimeProvider time,
    ILogger<WorkspaceWriter> log) : ITicketChat, IEventHandler, IHostedService, IDisposable
{
    private const string Asking = "asking";
    private const string Waiting = "queued";

    private readonly KeyedResources<SemaphoreSlim> _gates = new(() => new SemaphoreSlim(1, 1));
    private readonly ConcurrentDictionary<string, Handover> _takeovers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Handover> _resumes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WriterDto> _told = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _life = new();

    private sealed class Handover(CancellationToken life, CancellationToken caller = default) : IDisposable
    {
        public CancellationTokenSource Cancel { get; } = caller.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(life, caller)
            : CancellationTokenSource.CreateLinkedTokenSource(life);

        public Task Done { get; set; } = Task.CompletedTask;

        public volatile string? WaitingFor;

        public void Dispose() => Cancel.Dispose();
    }

    private sealed record RequestRow(string Id, string Text, string State, string? Problem, long Created_At)
    {
        public WriterMessageDto ToDto() => new(Id, Text, Created_At, Problem);
    }

    // ================================================================ state

    public async Task<WriterDto> GetAsync(string ticketId, CancellationToken ct = default)
    {
        var row = await engine.ReadRowAsync(ticketId, ct).ConfigureAwait(false);
        var requests = await RequestsAsync(ticketId, ct).ConfigureAwait(false);
        var open = await sessions.ListForTicketAsync(ticketId, ct).ConfigureAwait(false);
        var writing = row?.Substate == "running";
        var chatWrites = open.Any(s => s.Mode == AgentMode.Write && WorkflowEngine.IsWorkingChat(s));
        var takeover = _takeovers.GetValueOrDefault(ticketId);
        var waitsForChat = _resumes.ContainsKey(ticketId) || (writing && await WaitsForChatAsync(ticketId, ct).ConfigureAwait(false));
        var phase = takeover is not null ? "pausing"
            : waitsForChat ? "waitingForChat"
            : row?.Reason == WorkflowReasons.PausedForChat ? "paused"
            : "idle";
        return new WriterDto(
            writing && !waitsForChat ? "workflow" : chatWrites ? "chat" : "none",
            phase,
            takeover?.WaitingFor,
            requests.Find(r => r.State == Asking)?.ToDto(),
            [.. requests.Where(r => r.State == Waiting).Select(r => r.ToDto())]);
    }

    private async Task<bool> WaitsForChatAsync(string ticketId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.ExecuteScalarAsync<string?>(new CommandDefinition("SELECT waiting FROM ticket_workflow WHERE ticket_id = @ticketId", new
        {
            ticketId,
        }, cancellationToken: ct)).ConfigureAwait(false) == WorkflowWaiting.Chat;
    }

    private async Task PublishAsync(string ticketId)
    {
        try
        {
            if (await tickets.GetAsync(ticketId, _life.Token).ConfigureAwait(false) is not { } ticket)
            {
                return;
            }

            var state = await GetAsync(ticketId, _life.Token).ConfigureAwait(false);
            if (_told.TryGetValue(ticketId, out var told) && told with { Queued = state.Queued } == state && told.Queued.SequenceEqual(state.Queued))
            {
                return;
            }

            _told[ticketId] = state;
            realtime.Enqueue(EventEnvelope.Create("writerChanged", state, ticket.ProjectId, ticketId, at: time.GetUtcNow()));
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The app stops.
        }
    }

    // ================================================================ messages that write

    public async Task<TicketMessageOutcome> AskAsync(string ticketId, string text, CancellationToken ct = default)
    {
        text = text.Trim();
        if (text.Length is 0 or > 100_000)
        {
            throw new WorkflowException("invalid_message", "Write a message first.");
        }

        using var gateReference = _gates.Rent(ticketId);
        var gate = gateReference.Value;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_takeovers.ContainsKey(ticketId) && await engine.RunningStepAsync(ticketId, ct).ConfigureAwait(false) is null)
            {
                return await SendAsync(ticketId, text, heir: null, ct).ConfigureAwait(false);
            }

            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
                "INSERT INTO chat_requests(id, ticket_id, text, state, created_at) VALUES (@id, @ticketId, @text, @state, @now)", new
                {
                    id = Ulid.NewUlid(time.GetUtcNow()),
                    ticketId,
                    text,
                    state = Asking,
                    now = Now(),
                }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        await PublishAsync(ticketId).ConfigureAwait(false);
        return TicketMessageOutcome.NeedsDecision;
    }

    public async Task<WriterDto> DecideAsync(string ticketId, string requestId, string choice, CancellationToken ct = default)
    {
        using var gateReference = _gates.Rent(ticketId);
        var gate = gateReference.Value;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var request = (await RequestsAsync(ticketId, ct).ConfigureAwait(false)).Find(r => r.Id == requestId && r.State == Asking)
                ?? throw new WorkflowException("already_decided", "This message was already handled.");
            if (_takeovers.ContainsKey(ticketId))
            {
                throw new WorkflowException("pausing", "The workflow already stops for your chat.");
            }

            switch (choice)
            {
                case "cancel":
                    await DeleteAsync(request.Id, ct).ConfigureAwait(false);
                    break;
                case "afterWorkflow":
                    await SetAsync(request.Id, Waiting, null).ConfigureAwait(false);
                    break;
                case "takeOver" when await engine.RunningStepAsync(ticketId, ct).ConfigureAwait(false) is null:
                    await SendRequestAsync(ticketId, request, heir: null, ct).ConfigureAwait(false);
                    break;
                case "takeOver":
                    if ((await engine.ReadRowAsync(ticketId, ct).ConfigureAwait(false))?.Col == "plan")
                    {
                        throw new WorkflowException("planning", "The code can change only after the plan is approved. Choose Run after workflow, or ask without editing.");
                    }

                    var handover = new Handover(_life.Token);
                    _takeovers[ticketId] = handover;
                    engine.BeginPause(ticketId);
                    handover.Done = Task.Run(() => TakeOverAsync(ticketId, request, handover), CancellationToken.None);
                    break;
                default:
                    throw new WorkflowException("invalid", "Choose afterWorkflow, takeOver or cancel.");
            }
        }
        finally
        {
            gate.Release();
        }

        await PublishAsync(ticketId).ConfigureAwait(false);
        return await GetAsync(ticketId, ct).ConfigureAwait(false);
    }

    public async Task<WriterDto> RemoveQueuedAsync(string ticketId, string id, CancellationToken ct = default)
    {
        if ((await RequestsAsync(ticketId, ct).ConfigureAwait(false)).Exists(r => r.Id == id && r.State == Waiting))
        {
            await DeleteAsync(id, ct).ConfigureAwait(false);
        }

        await PublishAsync(ticketId).ConfigureAwait(false);
        return await GetAsync(ticketId, ct).ConfigureAwait(false);
    }

    /// <param name="heir">Holds the writer lease for the chat, or null when the chat takes it by itself.</param>
    private async Task<TicketMessageOutcome> SendAsync(string ticketId, string text, string? heir, CancellationToken ct)
    {
        var chat = (await sessions.ListForTicketAsync(ticketId, ct).ConfigureAwait(false))
            .FirstOrDefault(s => s is { WorkflowStep: null, Mode: AgentMode.Write } && WorkflowEngine.IsOpen(s.Status));
        var id = chat?.Id ?? Ulid.NewUlid(time.GetUtcNow());
        if (heir is not null && await leases.HolderAsync(await WorkspaceAsync(ticketId, ct).ConfigureAwait(false), ct).ConfigureAwait(false) is { } held
            && held.HolderId == heir)
        {
            await leases.TransferAsync(held.Workspace, heir, id, ticketId, CancellationToken.None).ConfigureAwait(false);
        }

        try
        {
            if (chat is not null)
            {
                await sessions.SendAsync(id, text, MessageDelivery.Queue, ct).ConfigureAwait(false);
                return chat.Status == SessionStatus.Idle ? TicketMessageOutcome.Sent : TicketMessageOutcome.Queued;
            }

            var agent = await engine.ChatAgentAsync(ticketId, ct).ConfigureAwait(false);
            await sessions.StartAsync(new StartSessionRequest(ticketId, agent.Provider, AgentMode.Write, text, agent.ProfileId, agent.Model)
            {
                SessionId = id,
                Effort = agent.Effort,
                ContinueConversation = true,
                IncludeSummary = true,
            }, ct).ConfigureAwait(false);
            return TicketMessageOutcome.Sent;
        }
        catch (Exception ex)
        {
            if (heir is not null)
            {
                await leases.ReleaseAsync(id, CancellationToken.None).ConfigureAwait(false);
            }

            throw ex is SessionException problem ? new WorkflowException(problem.Code, problem.Message) : ex;
        }
    }

    private async Task SendRequestAsync(string ticketId, RequestRow request, string? heir, CancellationToken ct)
    {
        await SendAsync(ticketId, request.Text, heir, ct).ConfigureAwait(false);
        await DeleteAsync(request.Id, CancellationToken.None).ConfigureAwait(false);
    }

    // ================================================================ Pause & take over

    private async Task TakeOverAsync(string ticketId, RequestRow request, Handover handover)
    {
        var heir = "chat:" + request.Id;
        var ct = handover.Cancel.Token;
        string? problem = null;
        try
        {
            await StopWorkflowAsync(ticketId, heir, handover, ct).ConfigureAwait(false);

            // The workflow can also have ended by itself. Then there is nothing to resume.
            var row = await engine.ReadRowAsync(ticketId, ct).ConfigureAwait(false);
            var paused = row?.Reason == WorkflowReasons.PausedForChat;
            var workspace = await WorkspaceAsync(ticketId, ct).ConfigureAwait(false);
            while (await leases.TryAcquireAsync(workspace, "session", heir, ticketId, ct).ConfigureAwait(false) is { } holder)
            {
                await WaitAsync(ticketId, handover, WorkspaceLeaseHolders.IsTerminal(holder) ? "an agent in a terminal" : "another agent", ct).ConfigureAwait(false);
            }

            while (File.Exists(IndexLock(workspace)))
            {
                await WaitAsync(ticketId, handover, "Git", ct).ConfigureAwait(false);
            }

            await checkpoints.SaveAsync(ticketId, workspace, CheckpointReason.Takeover, null, ct).ConfigureAwait(false);
            if (paused)
            {
                var fingerprint = (await workspaces.FingerprintAsync(workspace, ct).ConfigureAwait(false)).Tree;
                ct.ThrowIfCancellationRequested();
                await SavePauseAsync(ticketId, fingerprint).ConfigureAwait(false);
            }

            await SendRequestAsync(ticketId, request, heir, CancellationToken.None).ConfigureAwait(false);
            log.LogInformation("Ticket {Ticket}: the chat took over from the workflow.", ticketId);
            return;
        }
        catch (OperationCanceledException)
        {
            // The user cancelled, or the app stops.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            problem = ex.Message;
            log.LogWarning("Ticket {Ticket}: the chat could not take over: {Reason}", ticketId, ex.Message);
        }
        finally
        {
            engine.EndPause(ticketId);
            _takeovers.TryRemove(ticketId, out _);
            handover.Dispose();
            if (!_life.IsCancellationRequested)
            {
                await leases.ReleaseAsync(heir, CancellationToken.None).ConfigureAwait(false);
                if (problem is not null)
                {
                    await SetAsync(request.Id, Asking, problem).ConfigureAwait(false);
                }

                if (await HasRequestAsync(ticketId, request.Id).ConfigureAwait(false))
                {
                    await GoOnAsync(ticketId).ConfigureAwait(false);
                }

                await PublishAsync(ticketId).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Result of waiting for a safe point and invoking a proposal apply callback.</summary>
    internal sealed record SafePointResult(bool Applied, bool Stopping, string? Problem);

    /// <summary>
    /// D45: waits for a safe point without interrupting any running agent, team, test or chat turn, takes the workspace lease, verifies there is no
    /// <c>index.lock</c>, saves a checkpoint, and then runs <paramref name="applyAsync"/>. Reports what it waits for via <see cref="GetAsync"/> and
    /// can be stopped with <see cref="CancelTakeoverAsync"/>.
    /// </summary>
    /// <param name="applyAsync">
    /// True when it started the workflow again. It must call <see cref="WorkflowEngine.EndPause"/> before the new step starts, or that step pauses
    /// itself. False when it changed nothing: then a workflow that paused for the safe point goes on.
    /// </param>
    internal async Task<SafePointResult> RunAtSafePointAsync(string ticketId, string heir, Func<CancellationToken, Task<bool>> applyAsync, CancellationToken ct)
    {
        Handover handover;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var gateReference = _gates.Rent(ticketId))
        {
            var gate = gateReference.Value;
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_takeovers.ContainsKey(ticketId))
                {
                    return new SafePointResult(false, false, "The workflow already waits for a safe point.");
                }

                handover = new Handover(_life.Token, ct)
                {
                    Done = done.Task,
                };
                _takeovers[ticketId] = handover;
                engine.BeginPause(ticketId);
            }
            finally
            {
                gate.Release();
            }
        }

        await PublishAsync(ticketId).ConfigureAwait(false);
        var applied = false;
        try
        {
            var token = handover.Cancel.Token;
            await WaitForIdleAsync(ticketId, handover, token).ConfigureAwait(false);
            var workspace = await WorkspaceAsync(ticketId, token).ConfigureAwait(false);
            while (await leases.TryAcquireAsync(workspace, "session", heir, ticketId, token).ConfigureAwait(false) is { } holder)
            {
                await WaitAsync(ticketId, handover, WorkspaceLeaseHolders.IsTerminal(holder) ? "an agent in a terminal" : "another agent", token).ConfigureAwait(false);
            }

            while (File.Exists(IndexLock(workspace)))
            {
                await WaitAsync(ticketId, handover, "Git", token).ConfigureAwait(false);
            }

            await checkpoints.SaveAsync(ticketId, workspace, CheckpointReason.Takeover, null, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            applied = await applyAsync(token).ConfigureAwait(false);
            return new SafePointResult(applied, false, null);
        }
        catch (OperationCanceledException)
        {
            var stopping = _life.IsCancellationRequested || ct.IsCancellationRequested;
            var problem = stopping
                ? "KanbanShift was closed before the change could be applied. Retry when you are ready."
                : "Waiting for a safe point was cancelled. Retry when you are ready.";
            return new SafePointResult(false, stopping, problem);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogWarning("Ticket {Ticket}: could not apply a proposal at a safe point: {Reason}", ticketId, ex.Message);
            return new SafePointResult(false, false, ex.Message);
        }
        finally
        {
            engine.EndPause(ticketId);
            _takeovers.TryRemove(ticketId, out _);
            await leases.ReleaseAsync(heir, CancellationToken.None).ConfigureAwait(false);
            if (!_life.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                if (!applied)
                {
                    await GoOnAsync(ticketId).ConfigureAwait(false);
                }

                await PublishAsync(ticketId).ConfigureAwait(false);
            }

            handover.Dispose();
            done.TrySetResult();
        }
    }

    /// <summary>Cancels a pending safe-point wait if one is active for <paramref name="ticketId"/>.</summary>
    internal async Task CancelSafePointWaitAsync(string ticketId)
    {
        if (_takeovers.TryGetValue(ticketId, out var handover))
        {
            try
            {
                await handover.Cancel.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // It ended at this moment.
            }
        }
    }

    /// <summary>Waits until no workflow step and no non-reader chat is running, without cutting into any tool or turn.</summary>
    private async Task WaitForIdleAsync(string ticketId, Handover handover, CancellationToken ct)
    {
        while (true)
        {
            if (await engine.RunningStepAsync(ticketId, ct).ConfigureAwait(false) is { } step)
            {
                var label = step.Team
                    ? "the team of agents"
                    : step.Step == Column.Testing
                        ? "the tests"
                        : step.SessionId is not null
                            ? "the running step"
                            : "the step to start";
                await WaitAsync(ticketId, handover, label, ct).ConfigureAwait(false);
                continue;
            }

            if ((await sessions.ListForTicketAsync(ticketId, ct).ConfigureAwait(false)).Any(s =>
                s.WorkflowStep is null && s.AgentRole != AgentRoles.Reader && s.Status != SessionStatus.Idle && WorkflowEngine.IsOpen(s.Status)))
            {
                await WaitAsync(ticketId, handover, "the answer in the chat", ct).ConfigureAwait(false);
                continue;
            }

            break;
        }
    }

    /// <summary>One agent stops where nothing is half done. Tests and teams end their step first: they cannot go on from the middle.</summary>
    private async Task StopWorkflowAsync(string ticketId, string heir, Handover handover, CancellationToken ct)
    {
        while (await engine.RunningStepAsync(ticketId, ct).ConfigureAwait(false) is { } step)
        {
            if (step.SessionId is { } sessionId)
            {
                await sessions.PauseAsync(sessionId, heir, work => Tell(ticketId, handover, work), ct).ConfigureAwait(false);
                await Task.Delay(options.LeasePollInterval, ct).ConfigureAwait(false);
                continue;
            }

            await WaitAsync(ticketId, handover, step.Team ? "the team of agents" : step.Step == Column.Testing ? "the tests" : "the step to start", ct).ConfigureAwait(false);
        }

        while ((await sessions.ListForTicketAsync(ticketId, ct).ConfigureAwait(false)).Any(s =>
            s.WorkflowStep is null && s.Status != SessionStatus.Idle && WorkflowEngine.IsOpen(s.Status)))
        {
            await WaitAsync(ticketId, handover, "the answer in the chat", ct).ConfigureAwait(false);
        }
    }

    private Task WaitAsync(string ticketId, Handover handover, string work, CancellationToken ct)
    {
        Tell(ticketId, handover, work);
        return Task.Delay(options.LeasePollInterval, ct);
    }

    private void Tell(string ticketId, Handover handover, string work)
    {
        if (handover.WaitingFor != work)
        {
            handover.WaitingFor = work;
            _ = PublishAsync(ticketId);
        }
    }

    /// <summary>The takeover ended before the chat got the workspace, so a step that already stopped starts again.</summary>
    private async Task GoOnAsync(string ticketId)
    {
        try
        {
            if ((await engine.ReadRowAsync(ticketId, default).ConfigureAwait(false))?.Reason == WorkflowReasons.PausedForChat)
            {
                await engine.ResumeAsync(ticketId, codeChanged: false, "takeoverCancelled", CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (WorkflowException ex)
        {
            log.LogWarning("Ticket {Ticket}: the workflow stays paused: {Reason}", ticketId, ex.Message);
        }
    }

    public async Task<WriterDto> CancelTakeoverAsync(string ticketId, CancellationToken ct = default)
    {
        if (_takeovers.TryGetValue(ticketId, out var handover))
        {
            try
            {
                await handover.Cancel.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // It ended at this moment.
            }

            await handover.Done.WaitAsync(ct).ConfigureAwait(false);
        }

        return await GetAsync(ticketId, ct).ConfigureAwait(false);
    }

    // ================================================================ Resume workflow

    public async Task<WriterDto> ResumeAsync(string ticketId, CancellationToken ct = default)
    {
        using var gateReference = _gates.Rent(ticketId);
        var gate = gateReference.Value;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if ((await engine.ReadRowAsync(ticketId, ct).ConfigureAwait(false))?.Reason != WorkflowReasons.PausedForChat || _takeovers.ContainsKey(ticketId))
            {
                throw new WorkflowException("not_paused", "This workflow is not paused.");
            }

            if (!_resumes.ContainsKey(ticketId))
            {
                if (await ChatWorksAsync(ticketId, ct).ConfigureAwait(false))
                {
                    var handover = new Handover(_life.Token);
                    _resumes[ticketId] = handover;
                    handover.Done = Task.Run(() => ResumeAfterChatAsync(ticketId, handover), CancellationToken.None);
                }
                else
                {
                    await ResumeNowAsync(ticketId, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            gate.Release();
        }

        await PublishAsync(ticketId).ConfigureAwait(false);
        return await GetAsync(ticketId, ct).ConfigureAwait(false);
    }

    private async Task ResumeAfterChatAsync(string ticketId, Handover handover)
    {
        var ct = handover.Cancel.Token;
        try
        {
            while (await ChatWorksAsync(ticketId, ct).ConfigureAwait(false))
            {
                await Task.Delay(options.LeasePollInterval, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            await ResumeNowAsync(ticketId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // It stays paused.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogWarning("Ticket {Ticket}: the workflow could not go on: {Reason}", ticketId, ex.Message);
        }
        finally
        {
            _resumes.TryRemove(ticketId, out _);
            handover.Dispose();
            await PublishAsync(ticketId).ConfigureAwait(false);
        }
    }

    private async Task ResumeNowAsync(string ticketId, CancellationToken ct)
    {
        string? before;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            before = await c.ExecuteScalarAsync<string?>(new CommandDefinition("SELECT fingerprint FROM workflow_pauses WHERE ticket_id = @ticketId", new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        }

        var workspace = await WorkspaceAsync(ticketId, ct).ConfigureAwait(false);
        string? now = null;
        try
        {
            now = (await workspaces.FingerprintAsync(workspace, ct).ConfigureAwait(false)).Tree;
        }
        catch (WorkspaceException ex)
        {
            log.LogDebug("Ticket {Ticket}: no fingerprint: {Reason}", ticketId, ex.Message);
        }

        // Unknown counts as changed: tests that run once more do no harm.
        await engine.ResumeAsync(ticketId, before is null || now is null || before != now, "resume", ct).ConfigureAwait(false);
    }

    private async Task<bool> ChatWorksAsync(string ticketId, CancellationToken ct) =>
        (await sessions.ListForTicketAsync(ticketId, ct).ConfigureAwait(false)).Any(WorkflowEngine.IsWorkingChat);

    /// <summary>Stops the waiting for the chat. The workflow stays paused, or the step that was about to start does not.</summary>
    public async Task<WriterDto> CancelWaitAsync(string ticketId, CancellationToken ct = default)
    {
        if (_resumes.TryGetValue(ticketId, out var handover))
        {
            try
            {
                await handover.Cancel.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // It ended at this moment.
            }

            await handover.Done.WaitAsync(ct).ConfigureAwait(false);
        }
        else if (await WaitsForChatAsync(ticketId, ct).ConfigureAwait(false))
        {
            await engine.CommandAsync(ticketId, "cancel", null, null, ct: ct).ConfigureAwait(false);
        }

        return await GetAsync(ticketId, ct).ConfigureAwait(false);
    }

    // ================================================================ after the workflow

    public bool CanHandle(string eventType) => eventType is WorkflowEvents.Changed or WorkflowEvents.WaitingChanged or SessionEventTypes.Changed;

    public Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        if (envelope.TicketId is { } ticketId)
        {
            // Never in the way of other events: sending a message starts a CLI.
            _ = Task.Run(() => FollowAsync(ticketId, envelope.Type == WorkflowEvents.Changed), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    private async Task FollowAsync(string ticketId, bool workflowChanged)
    {
        try
        {
            if (workflowChanged)
            {
                await ReleaseQueueAsync(ticketId).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogWarning("Ticket {Ticket}: the waiting messages could not be handled: {Reason}", ticketId, ex.Message);
        }

        await PublishAsync(ticketId).ConfigureAwait(false);
    }

    /// <summary>Sends what waited for the workflow when it is done. When it stopped before that, the user is asked again.</summary>
    private async Task ReleaseQueueAsync(string ticketId)
    {
        using var gateReference = _gates.Rent(ticketId);
        var gate = gateReference.Value;
        await gate.WaitAsync(_life.Token).ConfigureAwait(false);
        try
        {
            var waiting = (await RequestsAsync(ticketId, _life.Token).ConfigureAwait(false)).Where(r => r.State == Waiting).ToList();
            if (waiting.Count == 0 || await engine.ReadRowAsync(ticketId, _life.Token).ConfigureAwait(false) is not { } row || row.Substate == "running"
                || row.Reason == WorkflowReasons.FormalRunning)
            {
                return;
            }

            foreach (var request in waiting)
            {
                if (row.Col != "done")
                {
                    await SetAsync(request.Id, Asking, "The workflow stopped before it was done.").ConfigureAwait(false);
                    continue;
                }

                try
                {
                    await SendRequestAsync(ticketId, request, heir: null, CancellationToken.None).ConfigureAwait(false);
                }
                catch (WorkflowException ex)
                {
                    await SetAsync(request.Id, Asking, ex.Message).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    // ================================================================ start and stop

    /// <summary>Nothing goes on by itself after a restart (D9), so messages that waited for the workflow ask again.</summary>
    public Task StartAsync(CancellationToken cancellationToken) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE chat_requests SET state = 'asking', problem = 'KanbanShift was restarted before the workflow was done.' WHERE state = 'queued'",
            transaction: tx, cancellationToken: cancellationToken)), cancellationToken);

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _life.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_takeovers.Values.Concat(_resumes.Values).Select(h => h.Done)).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            log.LogWarning("A takeover did not stop in time.");
        }
    }

    public void Dispose()
    {
        _life.Dispose();
        _gates.Dispose();
    }

    // ================================================================ helpers

    private async Task<string> WorkspaceAsync(string ticketId, CancellationToken ct) =>
        (await engine.ReadRowAsync(ticketId, ct).ConfigureAwait(false))?.Workspace_Path
        ?? throw new WorkflowException("workspace_missing", "The ticket has no workspace.");

    /// <summary>The lock that Git holds while it writes. A linked worktree has its own.</summary>
    internal static string IndexLock(string workspace)
    {
        var git = Path.Combine(workspace, ".git");
        const string prefix = "gitdir: ";
        if (File.Exists(git) && File.ReadAllText(git) is { } link && link.StartsWith(prefix, StringComparison.Ordinal))
        {
            git = Path.GetFullPath(link[prefix.Length..].Trim(), workspace);
        }

        return Path.Combine(git, "index.lock");
    }

    private async Task<List<RequestRow>> RequestsAsync(string ticketId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return [.. await c.QueryAsync<RequestRow>(new CommandDefinition(
            "SELECT id, text, state, problem, created_at FROM chat_requests WHERE ticket_id = @ticketId ORDER BY created_at, rowid", new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false)];
    }

    private async Task<bool> HasRequestAsync(string ticketId, string id) =>
        (await RequestsAsync(ticketId, CancellationToken.None).ConfigureAwait(false)).Exists(r => r.Id == id);

    private Task<int> SetAsync(string id, string state, string? problem) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("UPDATE chat_requests SET state = @state, problem = @problem WHERE id = @id", new
        {
            id,
            state,
            problem,
        }, tx)));

    private Task<int> DeleteAsync(string id, CancellationToken ct) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("DELETE FROM chat_requests WHERE id = @id", new
        {
            id,
        }, tx, cancellationToken: ct)), ct);

    private Task<int> SavePauseAsync(string ticketId, string fingerprint) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO workflow_pauses(ticket_id, fingerprint, paused_at) VALUES (@ticketId, @fingerprint, @now)
            ON CONFLICT(ticket_id) DO UPDATE SET fingerprint = excluded.fingerprint, paused_at = excluded.paused_at
            """, new
            {
                ticketId,
                fingerprint,
                now = Now(),
            }, tx)));

    private long Now() => time.GetUtcNow().ToUnixTimeMilliseconds();
}
