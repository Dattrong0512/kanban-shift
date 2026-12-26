using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow;

internal sealed class StepRunHistory(SqliteDatabase db) : IStepRunHistory
{
    /// <summary>Well below SQLite's limit for parameters in one statement.</summary>
    private const int IdsPerQuery = 500;

    /// <summary>Filled by name: SQLite reports no column types for a UNION without rows or with a NULL, and a positional record needs them.</summary>
    private sealed class Row
    {
        public string Id { get; init; } = "";
        public string Ticket_Id { get; init; } = "";
        public string Step { get; init; } = "";
        public long Attempt { get; init; }
        public string Session_Id { get; init; } = "";
        public long Started_At { get; init; }
        public long? Ended_At { get; init; }
    }

    public async Task<IReadOnlyList<StepRunSpan>> ListBySessionsAsync(IReadOnlyCollection<string> sessionIds, CancellationToken ct = default)
    {
        var spans = new List<StepRunSpan>();
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        foreach (var ids in sessionIds.Distinct(StringComparer.Ordinal).Chunk(IdsPerQuery))
        {
            // D38: an agent of a team is not in step_runs. A retry can take its finished work over into a later run, but the agent still worked
            // in the run that was the latest one when it started: only that run says whether its work was a repetition.
            var rows = await c.QueryAsync<Row>(new CommandDefinition(
                """
                SELECT id, ticket_id, step, attempt, session_id, started_at, ended_at FROM (
                    SELECT id, ticket_id, step, attempt, session_id, started_at, ended_at, rowid AS run_order
                    FROM step_runs WHERE session_id IN @ids
                    UNION ALL
                    SELECT r.id, r.ticket_id, r.step,
                        MIN(r.attempt, (SELECT COUNT(*) FROM step_runs e
                            WHERE e.ticket_id = r.ticket_id AND e.step = r.step AND e.revision = r.revision AND e.started_at <= a.started_at)),
                        a.session_id, a.started_at, a.ended_at, r.rowid
                    FROM step_agents a JOIN step_runs r ON r.id = a.step_run_id
                    WHERE a.session_id IN @ids
                )
                ORDER BY started_at, run_order
                """, new
                {
                    ids,
                }, cancellationToken: ct)).ConfigureAwait(false);
            spans.AddRange(rows.Select(r => new StepRunSpan(r.Id, r.Ticket_Id, r.Step, (int)r.Attempt, r.Session_Id, r.Started_At, r.Ended_At)));
        }

        return spans;
    }
}
