using Dapper;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Tickets;

/// <summary>
/// Keeps the card's column/substate (owned by the workflow module) on the tickets row so board queries stay one table,
/// then tells the board (TicketUpdated). Idempotent: re-applying the same event writes the same values.
/// </summary>
internal sealed class WorkflowMirror(SqliteDatabase db, OutboxSignal outbox, TimeProvider time, ILoggerFactory logs) : IEventHandler
{
    private readonly ILogger _events = logs.CreateLogger(ConsoleEventsProvider.Category);

    public bool CanHandle(string eventType) => eventType == WorkflowEvents.Changed;

    public async Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        var p = envelope.Payload;
        var ticketId = p.GetProperty("ticketId").GetString();
        var column = p.GetProperty("column").GetString();
        var substate = p.GetProperty("substate").GetString();
        var reason = p.TryGetProperty("reason", out var r) ? r.GetString() : null;
        var issueKey = await db.WriteAsync(async (c, tx) =>
        {
            var key = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                """
                UPDATE tickets SET board_column = @column, substate = @substate, substate_reason = @reason, last_activity_at = @at
                WHERE id = @ticketId AND (board_column IS NOT @column OR substate IS NOT @substate OR substate_reason IS NOT @reason)
                RETURNING issue_key
                """, new
                {
                    ticketId,
                    column,
                    substate = substate == "idle" ? null : substate,
                    reason,
                    at = envelope.At,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (key is not null)
            {
                await EventStore.AppendAsync(c, tx, EventEnvelope.Create(TicketEvents.Updated, new
                {
                    ticketId,
                    column,
                    substate,
                }, envelope.ProjectId, ticketId, at: time.GetUtcNow()), ct).ConfigureAwait(false);
            }

            return key;
        }, ct).ConfigureAwait(false);
        if (issueKey is not null)
        {
            _events.LogInformation("{Ticket}: {Step}", issueKey, Describe(column, substate, reason));
            outbox.Notify();
        }
    }

    private static string Describe(string? column, string? substate, string? reason)
    {
        var step = column switch
        {
            "backlog" => "Backlog",
            "explain" => "Explain",
            "plan" => "Plan",
            "planReview" => "Plan Review",
            "implement" => "Implement",
            "testing" => "Testing",
            "codeReview" => "Code Review",
            "done" => "Done",
            _ => column ?? "",
        };
        var state = substate switch
        {
            "running" => " is running",
            "awaitingUser" => " waits for you",
            "blocked" => " is blocked",
            "interrupted" => " was interrupted",
            _ => "",
        };
        return step + state + (reason is null ? "" : $" ({reason})");
    }
}
