using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow.Evidence;

/// <summary>The verification runs (D10) and their <c>test_evidence</c> rows.</summary>
internal sealed class TestEvidenceSource(SqliteDatabase db, TimeProvider time) : IEvidenceSource
{
    private sealed record RunRow(string Id, string Ticket_Id, string Project_Id, string Status, long Started_At);

    private sealed record FileRow(string Id, string Relative_Path);

    public string Kind => "test";

    public async Task<IReadOnlyList<EvidenceRun>> ListRunsAsync(CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<RunRow>(new CommandDefinition(
            """
            SELECT r.id, r.ticket_id, w.project_id, r.status, r.started_at
            FROM test_results r JOIN ticket_workflow w ON w.ticket_id = r.ticket_id
            ORDER BY r.started_at, r.rowid
            """, cancellationToken: ct)).ConfigureAwait(false);
        // Oldest first, so the position is the run number that the test report shows.
        return [.. rows.GroupBy(r => r.Ticket_Id).SelectMany(ticket => ticket.Select((r, index) =>
            new EvidenceRun(r.Id, r.Ticket_Id, r.Project_Id, index + 1, r.Status, r.Started_At, r.Status == "running")))];
    }

    public async Task<IReadOnlyList<EvidenceFileRecord>> ListFilesAsync(string runId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<FileRow>(new CommandDefinition(
            "SELECT id, relative_path FROM test_evidence WHERE test_result_id = @runId AND deleted_at IS NULL", new
            {
                runId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return [.. rows.Select(r => new EvidenceFileRecord(r.Id, r.Relative_Path))];
    }

    public Task MarkDeletedAsync(IReadOnlyList<string> fileIds, CancellationToken ct = default) =>
        db.WriteAsync(async (c, tx) =>
        {
            var now = time.GetUtcNow().ToUnixTimeMilliseconds();
            foreach (var id in fileIds)
            {
                await c.ExecuteAsync(new CommandDefinition("UPDATE test_evidence SET deleted_at = @now WHERE id = @id AND deleted_at IS NULL", new
                {
                    id,
                    now,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            }
        }, ct);
}
