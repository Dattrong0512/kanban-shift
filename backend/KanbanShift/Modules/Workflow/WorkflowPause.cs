using System.Collections.Concurrent;
using Dapper;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow;

/// <summary>D43: the workflow stops for the user's chat, and waits for a chat that writes. It never cuts into either.</summary>
internal sealed partial class WorkflowEngine
{
    private readonly ConcurrentDictionary<string, bool> _pausing = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _life = new();

    /// <param name="SessionId">The one agent of the step. Null while the step starts, for tests, and for a team: these are waited for.</param>
    internal sealed record RunningStep(Column Step, string? SessionId, bool Team);

    private static StepOutcome PausedOutcome => new(OutcomeKind.Interrupted, WorkflowReasons.PausedForChat, "You took over in the chat. Resume the workflow when you are done.");

    /// <summary>From now on no step of the ticket starts, until <see cref="EndPause"/>.</summary>
    internal void BeginPause(string ticketId) => _pausing[ticketId] = true;

    internal void EndPause(string ticketId) => _pausing.TryRemove(ticketId, out _);

    /// <summary>What runs for the ticket now, or null when the workflow stands still.</summary>
    internal async Task<RunningStep?> RunningStepAsync(string ticketId, CancellationToken ct)
    {
        if (await ReadRowAsync(ticketId, ct).ConfigureAwait(false) is not { } row || row.State.Substate != Contracts.Substate.Running)
        {
            return null;
        }

        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var run = await c.QueryFirstOrDefaultAsync<(string? SessionId, string? Phase)>(new CommandDefinition(
            "SELECT session_id, phase FROM step_runs WHERE ticket_id = @ticketId AND status = 'running' LIMIT 1", new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        var alone = run.Phase is null && row.State.Column != Column.Testing;
        return new RunningStep(row.State.Column, alone ? run.SessionId : null, run.Phase is not null);
    }

    /// <summary>
    /// Goes on with a paused workflow. <paramref name="codeChanged"/>: the chat changed the code, so results that describe the old code do not count.
    /// </summary>
    internal async Task<Decision> ResumeAsync(string ticketId, bool codeChanged, string cause, CancellationToken ct)
    {
        string? note = null;
        if (codeChanged && await ReadRowAsync(ticketId, ct).ConfigureAwait(false) is { } row)
        {
            var asked = await UnfinishedRequestAsync(ticketId, row.State.Column, row.State.Revision).ConfigureAwait(false);
            note = string.Join("\n\n", new[]
            {
                asked,
                "The user paused this workflow and changed the code in a chat. Read the current files first, and keep what the user changed.",
            }.OfType<string>());
        }

        return await ExecuteAsync(ticketId, new ResumeCommand(codeChanged, note), cause, "user", null, ct).ConfigureAwait(false);
    }

    /// <summary>Waits until no chat works on the ticket. False when the step was stopped or paused meanwhile.</summary>
    private async Task<bool> WaitForChatAsync(string ticketId, int revision, Column step)
    {
        var waited = false;
        while (!_pausing.ContainsKey(ticketId))
        {
            var list = await sessions.ListForTicketAsync(ticketId, _life.Token).ConfigureAwait(false);
            if (!list.Any(IsWorkingChat))
            {
                if (waited)
                {
                    await SetWaitingAsync(ticketId, revision, null, null).ConfigureAwait(false);
                }

                return true;
            }

            waited = true;
            await SetWaitingAsync(ticketId, revision, WorkflowWaiting.Chat, "Waiting for the chat to finish its answer.").ConfigureAwait(false);
            await Task.Delay(options.LeasePollInterval, _life.Token).ConfigureAwait(false);
            if (await ReadRowAsync(ticketId, _life.Token).ConfigureAwait(false) is not { } row || row.State.Revision != revision || row.State.Column != step
                || row.State.Substate != Contracts.Substate.Running)
            {
                return false;
            }
        }

        await CompleteAsync(ticketId, step, revision, null, PausedOutcome).ConfigureAwait(false);
        return false;
    }

    /// <summary>A chat with the ticket's agent that has work to do. A reader does not count: it runs beside a step.</summary>
    internal static bool IsWorkingChat(SessionDto s) =>
        s.WorkflowStep is null && s.AgentRole != AgentRoles.Reader && s.Status != SessionStatus.Idle && IsOpen(s.Status);

    /// <summary>D45: the session answers a question to the Lead, or did before the question went to a new one.</summary>
    private async Task<bool> IsLeadChatAsync(string sessionId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS(SELECT 1 FROM lead_messages WHERE session_id = @sessionId) OR EXISTS(SELECT 1 FROM lead_messages WHERE first_session_id = @sessionId)", new
            {
                sessionId,
            }, cancellationToken: ct)).ConfigureAwait(false);
    }

    /// <summary>The agent that writes for this ticket, for a chat that has not started yet.</summary>
    internal async Task<AgentChoiceDto> ChatAgentAsync(string ticketId, CancellationToken ct)
    {
        if (await ReadRowAsync(ticketId, ct).ConfigureAwait(false) is { } row && StepAgent(row, Column.Implement) is { } lead)
        {
            return lead;
        }

        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Ticket not found.");
        return await GetProjectDefaultsAsync(ticket.ProjectId, ct).ConfigureAwait(false) is { } defaults
            ? new AgentChoiceDto(defaults.CodeProvider, defaults.CodeProfileId, null, null)
            : new AgentChoiceDto(ProviderKind.ClaudeCode, null, null, null);
    }
}
