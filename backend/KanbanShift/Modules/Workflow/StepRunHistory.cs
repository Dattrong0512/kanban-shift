using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow;

internal sealed class StepRunHistory(SqliteDatabase db) : IStepRunHistory
{
    /// <summary>Well below SQLite's limit for parameters in one statement.</summary>
    private const int IdsPerQuery = 500;

    private sealed record Row(string Id, string Ticket_Id, string Step, long Attempt, string Session_Id, long Started_At, long? Ended_At);

    public async Task<IReadOnlyList<StepRunSpan>> ListBySessionsAsync(IReadOnlyCollection<string> sessionIds, CancellationToken ct = default)
    {
        var spans = new List<StepRunSpan>();
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        foreach (var ids in sessionIds.Distinct(StringComparer.Ordinal).Chunk(IdsPerQuery))
        {
            var rows = await c.QueryAsync<Row>(new CommandDefinition(
                """
                SELECT id, ticket_id, step, attempt, session_id, started_at, ended_at
                FROM step_runs WHERE session_id IN @ids ORDER BY started_at, rowid
                """, new
                {
                    ids,
                }, cancellationToken: ct)).ConfigureAwait(false);
            spans.AddRange(rows.Select(r => new StepRunSpan(r.Id, r.Ticket_Id, r.Step, (int)r.Attempt, r.Session_Id, r.Started_At, r.Ended_At)));
        }

        return spans;
    }
}
