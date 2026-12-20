using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Infrastructure.Events;

/// <summary>
/// P-4: events with audit/recovery value are written to `events` + `outbox` in the SAME transaction as the
/// business state change. The dispatcher delivers them after commit; a rollback leaves nothing behind.
/// </summary>
public sealed class EventStore(SqliteDatabase db, OutboxSignal signal)
{
    /// <summary>Append inside the caller's write transaction. Call <see cref="OutboxSignal.Notify"/> after commit (or use <see cref="PublishAsync"/>).</summary>
    public static async Task AppendAsync(SqliteConnection c, SqliteTransaction tx, EventEnvelope e, CancellationToken ct = default)
    {
        await c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO events(id, type, project_id, ticket_id, session_id, workflow_run_id, payload_json, at)
            VALUES (@Id, @Type, @ProjectId, @TicketId, @SessionId, @WorkflowRunId, @PayloadJson, @At);
            INSERT INTO outbox(event_id) VALUES (@Id);
            """,
            new
            {
                e.Id,
                e.Type,
                e.ProjectId,
                e.TicketId,
                e.SessionId,
                e.WorkflowRunId,
                PayloadJson = e.Payload.GetRawText(),
                e.At
            },
            tx, cancellationToken: ct)).ConfigureAwait(false);
    }

    /// <summary>Standalone publish (own transaction) + wake the dispatcher.</summary>
    public async Task PublishAsync(EventEnvelope e, CancellationToken ct = default)
    {
        await db.WriteAsync((c, tx) => AppendAsync(c, tx, e, ct), ct).ConfigureAwait(false);
        signal.Notify();
    }

    internal static EventEnvelope FromRow(EventRow r) =>
        new(r.Id, r.Type, r.At, JsonElement.Parse(r.PayloadJson), r.ProjectId, r.TicketId, r.SessionId, r.WorkflowRunId);
}

internal sealed record EventRow(long OutboxId, string Id, string Type, string? ProjectId, string? TicketId, string? SessionId,
    string? WorkflowRunId, string PayloadJson, long At, long Attempts);

/// <summary>Wakes background loops early instead of waiting for the next poll.</summary>
public sealed class OutboxSignal : IDisposable
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Notify()
    {
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // already signalled
        }
    }

    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);

    public void Dispose() => _signal.Dispose();
}
