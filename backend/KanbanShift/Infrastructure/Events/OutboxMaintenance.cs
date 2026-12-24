using Dapper;
using KanbanShift.Infrastructure.Sqlite;

namespace KanbanShift.Infrastructure.Events;

internal sealed record DeadLetter(long Id, string Type, long Attempts, string Error, long FailedAt);

internal sealed class OutboxMaintenance(SqliteDatabase db, OutboxSignal signal)
{
    public async Task<IEnumerable<DeadLetter>> ListAsync(long after, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QueryAsync<DeadLetter>(new CommandDefinition("""
            SELECT o.id AS Id, e.type AS Type, o.attempts AS Attempts, o.last_error AS Error, o.dispatched_at AS FailedAt
            FROM outbox o JOIN events e ON e.id = o.event_id
            WHERE o.dispatched_at IS NOT NULL AND o.last_error LIKE 'DEAD:%' AND o.id > @after
            ORDER BY o.id LIMIT 50
            """, new { after }, cancellationToken: ct)).ConfigureAwait(false);
    }

    public async Task RetryAsync(long id, CancellationToken ct)
    {
        var changed = await db.WriteAsync((c, tx) => c.ExecuteAsync("""
            UPDATE outbox SET dispatched_at = NULL, attempts = 0, last_error = NULL
            WHERE id = @id AND dispatched_at IS NOT NULL AND last_error LIKE 'DEAD:%'
            """, new { id }, tx), ct).ConfigureAwait(false);
        if (changed > 0)
        {
            signal.Notify();
        }
    }

    internal static Task<int> CleanAsync(SqliteDatabase db, long before, int limit, CancellationToken ct) =>
        db.WriteAsync(async (c, tx) =>
        {
            var ids = (await c.QueryAsync<string>("""
                SELECT event_id FROM outbox WHERE dispatched_at < @before
                    AND (last_error IS NULL OR last_error NOT LIKE 'DEAD:%')
                ORDER BY dispatched_at, id LIMIT @limit
                """, new { before, limit }, tx).ConfigureAwait(false)).AsList();
            if (ids.Count > 0)
            {
                await c.ExecuteAsync("""
                    DELETE FROM outbox WHERE event_id IN @ids;
                    DELETE FROM events WHERE id IN @ids AND type IN ('ProviderChanged', 'GitChanged', 'TicketDiffStatsChanged');
                    """, new { ids }, tx).ConfigureAwait(false);
            }

            return ids.Count;
        }, ct);
}
