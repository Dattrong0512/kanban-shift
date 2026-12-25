using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.Workflow.Team;

internal static class StepAgentRoles
{
    /// <summary>The Lead, while it divides the plan.</summary>
    public const string Split = "split";

    public const string Worker = "worker";
    public const string Reviewer = "reviewer";

    /// <summary>The Lead, while it answers a question of a worker.</summary>
    public const string Clarify = "clarify";
}

internal static class StepAgentStatus
{
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
    public const string Interrupted = "interrupted";
}

/// <summary>One attempt of one agent of a team run (<c>step_agents</c>).</summary>
internal sealed record StepAgentRow(
    string Id,
    string Step_Run_Id,
    string Ticket_Id,
    string Role,
    long Position,
    long Attempt,
    string Label,
    string Agent_Json,
    string? Task_Json,
    string Status,
    string? Session_Id,
    string? Worktree_Path,
    string? Result_Commit,
    string? Output_Json,
    string? Detail,
    long Started_At,
    long? Ended_At)
{
    public AgentChoiceDto Agent => JsonSerializer.Deserialize<AgentChoiceDto>(Agent_Json, EventEnvelope.Json)!;

    public bool IsRunning => Status == StepAgentStatus.Running;

    public JsonNode? Task => Task_Json is null ? null : JsonNode.Parse(Task_Json);

    public JsonNode? Output => Output_Json is null ? null : JsonNode.Parse(Output_Json);

    public TeamAgentDto ToDto() => new(Id, Role, (int)Position, Label, Agent, Status, Session_Id, StepContracts.Str(Task?["title"]),
        StepContracts.Str(Output?["summary"]), Detail, Started_At, Ended_At)
    {
        Attempt = (int)Attempt,
    };
}

/// <summary>
/// D38: the agents of team runs. Events of their sessions can arrive twice, late or at the same time, so every change of an agent only applies
/// while the agent still runs, and new agents are only added to a run that still runs.
/// </summary>
internal sealed class StepAgents(SqliteDatabase db, OutboxSignal outbox, TimeProvider time)
{
    private const string Columns =
        "id, step_run_id, ticket_id, role, position, attempt, label, agent_json, task_json, status, session_id, worktree_path, result_commit, " +
        "output_json, detail, started_at, ended_at";

    /// <summary>The agent that uses this session, or null when the session is not part of a team run.</summary>
    public async Task<StepAgentRow?> FindBySessionAsync(string sessionId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QueryFirstOrDefaultAsync<StepAgentRow>(new CommandDefinition(
            $"SELECT {Columns} FROM step_agents WHERE session_id = @sessionId", new
            {
                sessionId,
            }, cancellationToken: ct)).ConfigureAwait(false);
    }

    /// <summary>All attempts of all agents of a run: the split, then workers or reviewers by position and attempt.</summary>
    public async Task<IReadOnlyList<StepAgentRow>> ListAsync(string stepRunId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await ListAsync(c, null, stepRunId, ct).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<StepAgentRow>> ListAsync(SqliteConnection c, SqliteTransaction? tx, string stepRunId,
        CancellationToken ct = default) =>
        [.. await c.QueryAsync<StepAgentRow>(new CommandDefinition(
            $"SELECT {Columns} FROM step_agents WHERE step_run_id = @stepRunId ORDER BY role = 'split' DESC, role, position, attempt", new
            {
                stepRunId,
            }, tx, cancellationToken: ct)).ConfigureAwait(false)];

    /// <summary>
    /// A new running agent. Its session id is chosen here, so that it is stored before the session starts and no event can arrive for an unknown
    /// session. Use it as <c>StartSessionRequest.SessionId</c>.
    /// </summary>
    public StepAgentRow New(string stepRunId, string ticketId, string role, int position, int attempt, string label, AgentChoiceDto agent,
        string? taskJson = null, string? worktreePath = null) =>
        new(Ulid.NewUlid(time.GetUtcNow()), stepRunId, ticketId, role, position, attempt, label, JsonSerializer.Serialize(agent, EventEnvelope.Json),
            taskJson, StepAgentStatus.Running, Ulid.NewUlid(time.GetUtcNow()), worktreePath, null, null, null, Now(), null);

    /// <summary>Stores agents in the transaction that stores or checks their run.</summary>
    public static async Task InsertAsync(SqliteConnection c, SqliteTransaction tx, IEnumerable<StepAgentRow> agents)
    {
        foreach (var agent in agents)
        {
            await c.ExecuteAsync(new CommandDefinition(
                $"""
                INSERT INTO step_agents({Columns})
                VALUES (@Id, @Step_Run_Id, @Ticket_Id, @Role, @Position, @Attempt, @Label, @Agent_Json, @Task_Json, @Status, @Session_Id, @Worktree_Path,
                    @Result_Commit, @Output_Json, @Detail, @Started_At, @Ended_At)
                """, agent, tx)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Gives finished agents of an earlier run to the run that reuses their work. They are moved and not copied: a session belongs to one agent,
    /// and its usage must not count twice.
    /// </summary>
    public static Task<int> MoveAsync(SqliteConnection c, SqliteTransaction tx, IReadOnlyCollection<string> agentIds, string toStepRunId) =>
        c.ExecuteAsync(new CommandDefinition("UPDATE step_agents SET step_run_id = @toStepRunId WHERE id IN @agentIds", new
        {
            toStepRunId,
            agentIds,
        }, tx));

    /// <summary>
    /// Moves a running run on, all or nothing: its phase, its snapshot, its state and new agents. Null values stay as they are. False when the run
    /// was closed in the meantime; then nothing changed and nothing may be started for it.
    /// </summary>
    public async Task<bool> AdvanceAsync(string stepRunId, string? phase = null, string? snapshotCommit = null, TeamRunState? state = null,
        IReadOnlyList<StepAgentRow>? agents = null)
    {
        var changed = await db.WriteAsync(async (c, tx) =>
        {
            var ticketId = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                """
                UPDATE step_runs SET phase = COALESCE(@phase, phase), snapshot_commit = COALESCE(@snapshotCommit, snapshot_commit),
                    team_state_json = COALESCE(@state, team_state_json)
                WHERE id = @stepRunId AND status = 'running'
                RETURNING ticket_id
                """, new
                {
                    stepRunId,
                    phase,
                    snapshotCommit,
                    state = state?.ToJson(),
                }, tx)).ConfigureAwait(false);
            if (ticketId is null)
            {
                return false;
            }

            await InsertAsync(c, tx, agents ?? []).ConfigureAwait(false);
            await AnnounceAsync(c, tx, ticketId, stepRunId, time.GetUtcNow()).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
        if (changed)
        {
            outbox.Notify();
        }

        return changed;
    }

    /// <summary>
    /// Records how an agent ended. False when it already ended: the event came twice or too late, and the caller must not act on it again.
    /// </summary>
    public async Task<bool> FinishAsync(string agentId, string status, string? detail = null, JsonNode? output = null, string? resultCommit = null)
    {
        var changed = await db.WriteAsync(async (c, tx) =>
        {
            var agent = await c.QueryFirstOrDefaultAsync<(string? TicketId, string? StepRunId)>(new CommandDefinition(
                """
                UPDATE step_agents SET status = @status, detail = @detail, output_json = @output, result_commit = @resultCommit, ended_at = @now
                WHERE id = @agentId AND status = 'running'
                RETURNING ticket_id, step_run_id
                """, new
                {
                    agentId,
                    status,
                    detail,
                    output = output?.ToJsonString(),
                    resultCommit,
                    now = Now(),
                }, tx)).ConfigureAwait(false);
            if (agent.TicketId is null)
            {
                return false;
            }

            await AnnounceAsync(c, tx, agent.TicketId, agent.StepRunId, time.GetUtcNow()).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
        if (changed)
        {
            outbox.Notify();
        }

        return changed;
    }

    /// <summary>
    /// Closes agents whose run is closed. Every place that closes a run calls it in the same transaction, so no agent outlives its run.
    /// A null <paramref name="ticketId"/> means all tickets.
    /// </summary>
    public static Task<int> CloseOrphansAsync(SqliteConnection c, SqliteTransaction tx, string? ticketId, string status, string detail, long now,
        CancellationToken ct = default) =>
        c.ExecuteAsync(new CommandDefinition(
            """
            UPDATE step_agents SET status = @status, detail = COALESCE(detail, @detail), ended_at = @now
            WHERE status = 'running' AND (@ticketId IS NULL OR ticket_id = @ticketId)
                AND NOT EXISTS (SELECT 1 FROM step_runs r WHERE r.id = step_agents.step_run_id AND r.status = 'running')
            """, new
            {
                ticketId,
                status,
                detail,
                now,
            }, tx, cancellationToken: ct));

    /// <summary>
    /// Tells the app that a team run changed, or the team of a ticket when there is no run. The caller notifies the outbox after its commit.
    /// <see cref="WorkflowEvents.Changed"/> stays reserved for changes of the step: other modules act on it.
    /// </summary>
    public static async Task AnnounceAsync(SqliteConnection c, SqliteTransaction tx, string ticketId, string? stepRunId, DateTimeOffset at)
    {
        var projectId = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT project_id FROM ticket_workflow WHERE ticket_id = @ticketId", new
            {
                ticketId,
            }, tx)).ConfigureAwait(false);
        await EventStore.AppendAsync(c, tx, EventEnvelope.Create(WorkflowEvents.TeamChanged, new
        {
            ticketId,
            stepRunId,
        }, projectId, ticketId, at: at)).ConfigureAwait(false);
    }

    private long Now() => time.GetUtcNow().ToUnixTimeMilliseconds();
}
