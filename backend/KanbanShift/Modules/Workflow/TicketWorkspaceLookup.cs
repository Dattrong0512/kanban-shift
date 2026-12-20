using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Workflow;

/// <summary>Resolves a ticket's active workflow workspace path so standalone ticket chat runs in the ticket's worktree.</summary>
internal sealed class TicketWorkspaceLookup(SqliteDatabase db) : ITicketWorkspaceLookup
{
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
