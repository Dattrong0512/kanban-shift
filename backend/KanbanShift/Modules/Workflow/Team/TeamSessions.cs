using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow.Team;

/// <summary>
/// D38: runs one agent of a team and waits for its answer. Events only complete the wait: work in the event loop would hold up every ticket.
/// </summary>
internal sealed partial class TeamSessions(WorkerMailbox mailbox, ISessions sessions, StepAgents agents, IProviderRegistry providers, ILogger<TeamSessions> logger)
{
    private static readonly TimeSpan EndTime = TimeSpan.FromSeconds(20);

    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);

    /// <param name="Output">The structured answer. Null when the agent failed or stopped.</param>
    /// <param name="Code">Why there is no answer: the code of the session or of the turn.</param>
    internal sealed record Answer(JsonNode? Output, string? Code = null, string? Detail = null)
    {
        /// <summary>The user stopped this agent. Nobody starts it again.</summary>
        public bool Stopped => Code is "stopped_by_user" or "interrupted" or "workflow_stopped" or "opened_in_terminal" or "cancelled";
    }

    private sealed record Pending(TeamWaits Waits)
    {
        public TaskCompletionSource<Answer> Signal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Starts the session of a stored agent and returns its answer when the session has ended, so its files are complete and its slot is free. An
    /// agent that cannot start gives an answer with the reason.
    /// </summary>
    public async Task<Answer> AskAsync(StepAgentRow agent, StartSessionRequest request, TeamWaits waits, CancellationToken ct)
    {
        var id = agent.Session_Id!;
        var pending = new Pending(waits);
        _pending[id] = pending;
        mailbox.Enter(agent);
        try
        {
            try
            {
                await sessions.StartAsync(request with { SessionId = id, AgentLabel = agent.Label }, ct).ConfigureAwait(false);
            }
            catch (SessionException ex)
            {
                return new Answer(null, ex.Code, ex.Message);
            }

            // The run can end between storing the agent and starting its session. Then nobody else knows this session.
            if (await agents.FindBySessionAsync(id, ct).ConfigureAwait(false) is not { IsRunning: true })
            {
                await EndAsync(id, SessionStatus.Cancelled, "workflow_stopped").ConfigureAwait(false);
                throw new TeamRunClosedException();
            }

            var answer = await pending.Signal.Task.WaitAsync(ct).ConfigureAwait(false);
            await EndAsync(id, answer.Output is null ? SessionStatus.Cancelled : SessionStatus.Completed, "step_completed").ConfigureAwait(false);
            return answer;
        }
        finally
        {
            mailbox.Leave(id);
            _pending.TryRemove(id, out _);
            await waits.LeftAsync(id).ConfigureAwait(false);
        }
    }

    /// <summary>The conversation in the CLI, for an agent that goes on with it. Null when it has none.</summary>
    public async Task<string?> ConversationAsync(string sessionId, CancellationToken ct) => (await sessions.GetAsync(sessionId, ct).ConfigureAwait(false))?.CliSessionId;

    /// <summary>Turns the first event that ends the work of an agent into its answer. Later ones change nothing.</summary>
    public async Task HandleAsync(string sessionId, EventEnvelope envelope)
    {
        if (!_pending.TryGetValue(sessionId, out var pending))
        {
            return;
        }

        var p = envelope.Payload;
        if (envelope.Type == SessionEventTypes.Changed)
        {
            var (status, code, detail) = (Text(p, "status"), Text(p, "code"), Text(p, "detail"));
            if (status is "queued" or "starting" or "running")
            {
                await pending.Waits.ChangedAsync(sessionId, status == "queued" ? WorkflowEngine.SessionWaiting(code, detail) : null, status != "queued")
                    .ConfigureAwait(false);
            }
            else if (status is "failed" or "cancelled" or "interrupted" or "completed")
            {
                pending.Signal.TrySetResult(new Answer(null, code ?? status, detail));
            }

            return;
        }

        if (envelope.Type != SessionEventTypes.TurnCompleted)
        {
            return;
        }

        var turn = Text(p, "status");
        var isError = p.TryGetProperty("isError", out var e) && e.ValueKind == JsonValueKind.True;
        pending.Signal.TrySetResult(turn == "interrupted"
            ? new Answer(null, "interrupted", "The agent was stopped.")
            : isError || turn is not ("completed" or "success" or null)
                ? new Answer(null, Text(p, "code") ?? "agent_error", Text(p, "message"))
                : p.TryGetProperty("structured", out var structured) && structured.ValueKind == JsonValueKind.Object
                    ? new Answer(JsonNode.Parse(structured.GetRawText()))
                    : new Answer(null, "invalid_output", "The agent did not answer in the required form."));
    }

    /// <summary>Whether a second try can help. A limit, a refusal or a stop by the user stays as it is (D5).</summary>
    public async Task<bool> MayRetryAsync(Answer answer, AgentChoiceDto agent, CancellationToken ct)
    {
        if (answer.Stopped || answer.Code is "rate_limited" or "provider_policy" or "provider_blocked" or "unknown_profile" or "workspace_missing" or "invalid_request")
        {
            return false;
        }

        if (answer.Code != "auth_expired")
        {
            return true;
        }

        if (WorkflowEngine.IsUnrefreshableAuthError(answer.Detail))
        {
            return false;
        }

        try
        {
            return (await providers.CheckAuthAsync(agent.Provider, ct).ConfigureAwait(false)).Auth.State == AuthState.LoggedIn;
        }
        catch (ProviderException ex)
        {
            LogNoSignIn(logger, ex.Code);
            return false;
        }
    }

    /// <summary>Why an agent has no answer, in words for the user.</summary>
    public static string Why(Answer answer) => answer.Code switch
    {
        "rate_limited" => "The provider's usage limit was reached.",
        "auth_expired" => answer.Detail ?? "The provider sign-in expired.",
        "provider_policy" => "The provider refused requests from this account.",
        "stopped_by_user" or "interrupted" => "It was stopped.",
        _ => answer.Detail ?? answer.Code ?? "The agent failed.",
    };

    /// <summary>Returns when the session has ended: its program can still have files of its folder open for a moment.</summary>
    private async Task EndAsync(string id, SessionStatus status, string code)
    {
        var deadline = Environment.TickCount64 + (long)EndTime.TotalMilliseconds;
        try
        {
            while (await sessions.GetAsync(id).ConfigureAwait(false) is
                {
                    Status: SessionStatus.Queued or SessionStatus.Starting or SessionStatus.Running or SessionStatus.AwaitingApproval or SessionStatus.Idle,
                })
            {
                await sessions.EndAsync(id, status, code).ConfigureAwait(false);
                if (Environment.TickCount64 > deadline)
                {
                    LogStillRunning(logger, id);
                    return;
                }

                await Task.Delay(50).ConfigureAwait(false);
            }
        }
        catch (SessionException ex)
        {
            LogNotEnded(logger, id, ex.Code);
        }
    }

    private static string? Text(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [LoggerMessage(Level = LogLevel.Warning, Message = "The session {Session} of a team did not end in time")]
    private static partial void LogStillRunning(ILogger logger, string session);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Ending the session {Session} of a team: {Code}")]
    private static partial void LogNotEnded(ILogger logger, string session, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not check the sign-in of an agent: {Code}")]
    private static partial void LogNoSignIn(ILogger logger, string code);
}

/// <summary>The run of a team ended while one of its agents was about to start. Nothing is left to do for it.</summary>
internal sealed class TeamRunClosedException() : Exception("The team run has ended.");

/// <summary>D17: a ticket shows one reason to wait. A team waits only while none of its agents works.</summary>
internal sealed class TeamWaits(Func<string?, string?, Task> show)
{
    private readonly Lock _gate = new();
    private readonly HashSet<string> _working = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Waiting, string Detail)> _waiting = new(StringComparer.Ordinal);

    public Task ChangedAsync(string sessionId, (string Waiting, string Detail)? reason, bool working)
    {
        lock (_gate)
        {
            if (working)
            {
                _working.Add(sessionId);
            }

            if (reason is { } r)
            {
                _waiting[sessionId] = r;
            }
            else
            {
                _waiting.Remove(sessionId);
            }
        }

        return ShowAsync();
    }

    public Task LeftAsync(string sessionId)
    {
        lock (_gate)
        {
            _working.Remove(sessionId);
            _waiting.Remove(sessionId);
        }

        return ShowAsync();
    }

    private Task ShowAsync()
    {
        (string Waiting, string Detail)? reason;
        lock (_gate)
        {
            reason = _working.Count > 0 || _waiting.Count == 0 ? null : _waiting.Values.First();
        }

        return show(reason?.Waiting, reason?.Detail);
    }
}
