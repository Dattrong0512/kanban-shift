using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Git;

internal sealed class PullRequestTracker(SqliteDatabase db, GitHubCli github, OutboxSignal signal, ILogger<PullRequestTracker> log) : BackgroundService, ITicketRemovalHook, IProjectRemovalHook
{
    private sealed record Row(string TicketId, string ProjectId, string Branch, string Repository, string Snapshot, long Failures, long? NextPoll);
    private const string Rows = """
        SELECT ticket_id TicketId, project_id ProjectId, branch Branch, repository Repository,
               snapshot Snapshot, failures Failures, next_poll NextPoll FROM ticket_pull_requests
        """;

    private readonly SemaphoreSlim _commands = new(1);
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public async Task<PullSnapshot?> CachedAsync(string ticketId, string branch, CancellationToken ct)
    {
        var row = await RowAsync(ticketId, branch, ct).ConfigureAwait(false);
        return row is null ? null : JsonSerializer.Deserialize<PullSnapshot>(row.Snapshot);
    }

    private async Task<Row?> RowAsync(string ticketId, string branch, CancellationToken ct)
    {
        using var connection = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await connection.QuerySingleOrDefaultAsync<Row>(Rows + " WHERE ticket_id=@ticketId AND branch=@branch",
            new { ticketId, branch }).ConfigureAwait(false);
    }

    public async Task<PullSnapshot?> RefreshAsync(string ticketId, string projectId, string branch, string repository,
        bool create, string? title, bool scheduled, CancellationToken ct)
    {
        await _commands.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var row = await RowAsync(ticketId, branch, ct).ConfigureAwait(false);
            if (scheduled && (row?.NextPoll is not long due || due > Now || row.Repository != repository))
            {
                return null;
            }

            var previous = row?.Repository == repository ? JsonSerializer.Deserialize<PullSnapshot>(row.Snapshot)! : new(repository, branch);
            var failures = 0L;
            PullSnapshot result;
            try
            {
                result = await github.FetchAsync(previous, create, title, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is GitOperationException or JsonException or InvalidOperationException or
                KeyNotFoundException or System.ComponentModel.Win32Exception or IOException)
            {
                failures = Math.Min((row?.Failures ?? 0) + 1, 5);
                result = previous with
                {
                    Error = ex is GitOperationException ? ex.Message : "Unable to read the GitHub CLI response. Check gh and refresh.",
                    Checks = "Unknown",
                    Failed = [],
                };
            }

            var json = JsonSerializer.Serialize(result);
            var changed = row?.Snapshot != json;
            long? next = result.Error is null && result.State is "Closed" or "Merged" ? null : Now + (60_000L << (int)failures);
            await db.WriteAsync(async (connection, tx) =>
            {
                await connection.ExecuteAsync("""
                    INSERT INTO ticket_pull_requests(ticket_id, project_id, branch, repository, snapshot, failures, next_poll)
                    VALUES (@ticketId,@projectId,@branch,@repository,@json,@failures,@next)
                    ON CONFLICT(ticket_id,branch) DO UPDATE SET repository=excluded.repository, snapshot=excluded.snapshot,
                        failures=excluded.failures,next_poll=excluded.next_poll
                    """, new { ticketId, projectId, branch, repository, json, failures, next }, tx).ConfigureAwait(false);
                if (changed)
                {
                    await EventStore.AppendAsync(connection, tx, EventEnvelope.Create("PullRequestChanged", new { branch }, projectId, ticketId), ct)
                        .ConfigureAwait(false);
                }
            }, ct).ConfigureAwait(false);
            if (changed)
            {
                signal.Notify();
            }
            return result;
        }
        finally
        {
            _commands.Release();
        }
    }

    public Task OnTicketRemovedAsync(string ticketId, CancellationToken ct = default) =>
        RemoveAsync("DELETE FROM ticket_pull_requests WHERE ticket_id=@id", ticketId, ct);

    public Task OnProjectRemovedAsync(string projectId, CancellationToken ct = default) =>
        RemoveAsync("DELETE FROM ticket_pull_requests WHERE project_id=@id", projectId, ct);

    private async Task RemoveAsync(string sql, string id, CancellationToken ct)
    {
        await _commands.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await db.WriteAsync((c, tx) => c.ExecuteAsync(sql, new { id }, tx), ct).ConfigureAwait(false);
        }
        finally
        {
            _commands.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromMinutes(1);
            try
            {
                IEnumerable<Row> due;
                using (var connection = await db.OpenReadAsync(stoppingToken).ConfigureAwait(false))
                {
                    due = await connection.QueryAsync<Row>(Rows + " WHERE next_poll <= @now ORDER BY next_poll LIMIT 32", new { now = Now })
                        .ConfigureAwait(false);
                }
                foreach (var row in due)
                {
                    await RefreshAsync(row.TicketId, row.ProjectId, row.Branch, row.Repository, false, null, true, stoppingToken).ConfigureAwait(false);
                }

                using var reader = await db.OpenReadAsync(stoppingToken).ConfigureAwait(false);
                var next = await reader.ExecuteScalarAsync<long?>("SELECT min(next_poll) FROM ticket_pull_requests WHERE next_poll IS NOT NULL")
                    .ConfigureAwait(false);
                if (next.HasValue)
                {
                    delay = TimeSpan.FromMilliseconds(Math.Clamp(next.Value - Now, 1, 60_000));
                }
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex)
            {
                log.LogWarning("GitHub tracking will retry after database error {Code}.", ex.SqliteErrorCode);
            }
            await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
        }
    }

    public override void Dispose()
    {
        _commands.Dispose();
        base.Dispose();
    }
}
