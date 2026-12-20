using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Tickets;

/// <summary>
/// Keeps the card's column/substate (owned by the workflow module) on the tickets row so board queries stay one table,
/// then tells the board (TicketUpdated). Idempotent: re-applying the same event writes the same values.
/// </summary>
internal sealed class WorkflowMirror(SqliteDatabase db, OutboxSignal outbox, TimeProvider time) : IEventHandler
{
    public bool CanHandle(string eventType) => eventType == WorkflowEvents.Changed;

    public async Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        var p = envelope.Payload;
        var ticketId = p.GetProperty("ticketId").GetString();
        var column = p.GetProperty("column").GetString();
        var substate = p.GetProperty("substate").GetString();
        var reason = p.TryGetProperty("reason", out var r) ? r.GetString() : null;
        var changed = await db.WriteAsync(async (c, tx) =>
        {
            var n = await c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE tickets SET board_column = @column, substate = @substate, substate_reason = @reason, last_activity_at = @at
                WHERE id = @ticketId AND (board_column IS NOT @column OR substate IS NOT @substate OR substate_reason IS NOT @reason)
                """, new
                {
                    ticketId,
                    column,
                    substate = substate == "idle" ? null : substate,
                    reason,
                    at = envelope.At,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (n > 0)
            {
                await EventStore.AppendAsync(c, tx, EventEnvelope.Create(TicketEvents.Updated, new
                {
                    ticketId,
                    column,
                    substate,
                }, envelope.ProjectId, ticketId, at: time.GetUtcNow()), ct).ConfigureAwait(false);
            }

            return n > 0;
        }, ct).ConfigureAwait(false);
        if (changed)
        {
            outbox.Notify();
        }
    }
}
