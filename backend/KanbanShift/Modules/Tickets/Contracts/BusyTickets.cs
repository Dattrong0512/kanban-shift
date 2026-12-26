using Dapper;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Sqlite;

namespace KanbanShift.Modules.Tickets.Contracts;

/// <summary>Names the tickets that a module works on now, for <see cref="IBusyWork"/>.</summary>
/// <param name="sql">Reads the module's own table: <c>TicketId</c> and <c>What</c>, a word for the user.</param>
public sealed class BusyTickets(SqliteDatabase db, ITickets tickets, string sql) : IBusyWork
{
    // A class, because SQLite does not know the type of a computed column.
    private sealed class Row
    {
        public string TicketId { get; init; } = "";
        public string What { get; init; } = "";
    }

    public async Task<IReadOnlyList<string>> BusyAsync(CancellationToken ct)
    {
        List<Row> rows;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            rows = (await c.QueryAsync<Row>(new CommandDefinition(sql, cancellationToken: ct)).ConfigureAwait(false)).AsList();
        }

        List<string> busy = [];
        foreach (var row in rows)
        {
            busy.Add($"{(await tickets.GetAsync(row.TicketId, ct).ConfigureAwait(false))?.IssueKey ?? "Ticket"}: {row.What}");
        }

        return busy;
    }
}
