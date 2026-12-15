using Dapper;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Infrastructure.Events;

/// <summary>
/// Delivers committed outbox events to every matching <see cref="IEventHandler"/> (at-least-once, in order).
/// A failing event is retried; after <see cref="MaxAttempts"/> it is dead-lettered so it cannot block the queue.
/// </summary>
public sealed class OutboxDispatcher(
    SqliteDatabase db,
    OutboxSignal signal,
    IEnumerable<IEventHandler> handlers,
    SecretRedactor redactor,
    ILogger<OutboxDispatcher> logger) : BackgroundService
{
    public const int MaxAttempts = 10;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private readonly IEventHandler[] _handlers = handlers.ToArray();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var delivered = await DispatchPendingAsync(stoppingToken).ConfigureAwait(false);
                if (delivered == 0)
                {
                    await signal.WaitAsync(PollInterval, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError("Outbox dispatch loop failed: {Error}", redactor.Redact(ex.Message));
                await Task.Delay(PollInterval, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    /// <returns>Number of events processed (delivered or dead-lettered).</returns>
    public async Task<int> DispatchPendingAsync(CancellationToken ct)
    {
        List<EventRow> batch;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            batch = (await c.QueryAsync<EventRow>(
                """
                SELECT o.id AS OutboxId, e.id AS Id, e.type AS Type, e.project_id AS ProjectId, e.ticket_id AS TicketId,
                       e.session_id AS SessionId, e.workflow_run_id AS WorkflowRunId, e.payload_json AS PayloadJson, e.at AS At,
                       o.attempts AS Attempts
                FROM outbox o JOIN events e ON e.id = o.event_id
                WHERE o.dispatched_at IS NULL
                ORDER BY o.id LIMIT 100
                """).ConfigureAwait(false)).ToList();
        }

        var processed = 0;
        foreach (var row in batch)
        {
            var envelope = EventStore.FromRow(row);
            string? error = null;
            foreach (var h in _handlers)
            {
                if (!h.CanHandle(envelope.Type))
                {
                    continue;
                }

                try
                {
                    await h.HandleAsync(envelope, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    error = $"{h.GetType().Name}: {redactor.Redact(ex.Message)}";
                    break;
                }
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (error is null)
            {
                await db.WriteAsync((c, tx) => c.ExecuteAsync(
                    "UPDATE outbox SET dispatched_at = @now WHERE id = @id", new
                    {
                        now,
                        id = row.OutboxId
                    }, tx), ct).ConfigureAwait(false);
                processed++;
                continue;
            }

            var attempts = row.Attempts + 1;
            var dead = attempts >= MaxAttempts;
            await db.WriteAsync((c, tx) => c.ExecuteAsync(
                "UPDATE outbox SET attempts = @attempts, last_error = @err, dispatched_at = @dispatched WHERE id = @id",
                new
                {
                    attempts,
                    err = dead ? "DEAD: " + error : error,
                    dispatched = dead ? now : (long?)null,
                    id = row.OutboxId
                }, tx), ct).ConfigureAwait(false);
            logger.LogWarning("Event {Type} {Id} failed (attempt {Attempt}{Dead}): {Error}", envelope.Type, envelope.Id, attempts, dead ? ", dead-lettered" : "", error);
            if (dead)
            {
                processed++;
                continue;
            }
            break; // keep ordering: retry this event on the next pass
        }
        return processed;
    }
}
