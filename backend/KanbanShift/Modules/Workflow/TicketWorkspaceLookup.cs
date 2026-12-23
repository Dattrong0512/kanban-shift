using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Workflow;

/// <summary>Resolves a ticket's active workflow workspace path so standalone ticket chat runs in the ticket's worktree.</summary>
internal sealed class TicketWorkspaceLookup(SqliteDatabase db) : ITicketWorkspaceLookup
{
    public async Task<string?> PlanContextAsync(string ticketId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.ExecuteScalarAsync<string>(new CommandDefinition(
            """
            SELECT substr(p.markdown, 1, 32000) || char(10) || COALESCE((
                SELECT substr(questions_json, 1, 8000) FROM review_results
                WHERE ticket_id = @ticketId AND revision = w.revision AND plan_version = p.version AND kind = 'plan'
                ORDER BY rowid DESC LIMIT 1), '')
            FROM plans p JOIN ticket_workflow w ON w.ticket_id = p.ticket_id
            WHERE p.ticket_id = @ticketId AND w.col IN ('plan', 'planReview') AND p.status <> 'superseded'
            ORDER BY p.version DESC LIMIT 1
            """, new { ticketId }, cancellationToken: ct)).ConfigureAwait(false);
    }

    public async Task<bool> IsPlanningAsync(string ticketId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS(SELECT 1 FROM ticket_workflow WHERE ticket_id = @ticketId AND col IN ('plan', 'planReview'))",
            new { ticketId }, cancellationToken: ct)).ConfigureAwait(false);
    }

    public async Task<string?> FindWorkspacePathAsync(string ticketId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var path = await c.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT workspace_path FROM ticket_workflow WHERE ticket_id = @ticketId AND col <> 'backlog'", new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(path) && Directory.Exists(path) ? path : null;
    }
}
