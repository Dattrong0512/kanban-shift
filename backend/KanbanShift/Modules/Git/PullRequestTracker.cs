using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Git;

internal sealed class PullRequestTracker(
    SqliteDatabase db,
    PullRequestProviderRegistry providers,
    OutboxSignal signal,
    ILogger<PullRequestTracker> log) : BackgroundService, ITicketRemovalHook, IProjectRemovalHook
{
    internal const long RunningPollMs = 20_000L;
    internal const long DefaultPollMs = 60_000L;

    private sealed record Row(
        string TicketId,
        string ProjectId,
        string Branch,
        string Repository,
        string Provider,
        string Host,
        string Snapshot,
        long Failures,
        long? NextPoll);

    private const string Rows = """
        SELECT ticket_id TicketId, project_id ProjectId, branch Branch, repository Repository,
               provider Provider, host Host, snapshot Snapshot, failures Failures, next_poll NextPoll
        FROM ticket_pull_requests
        """;

    private readonly SemaphoreSlim _commands = new(1);
    private readonly SemaphoreSlim _wake = new(0, 1);

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public async Task<PullSnapshot?> CachedAsync(string ticketId, string branch, CancellationToken ct)
    {
        var row = await RowAsync(ticketId, branch, ct).ConfigureAwait(false);
        return row is null ? null : Deserialize(row);
    }

    internal static PullSnapshot Deserialize(string json, string? provider = null, string? host = null)
    {
        var parsed = JsonSerializer.Deserialize<PullSnapshot>(json)
            ?? throw new JsonException("Pull request snapshot was null.");
        var effectiveProvider = string.IsNullOrWhiteSpace(parsed.Provider) ? (provider ?? "github") : parsed.Provider;
        var effectiveHost = string.IsNullOrWhiteSpace(parsed.Host) ? (host ?? "github.com") : parsed.Host;
        return parsed with
        {
            Provider = effectiveProvider,
            Host = effectiveHost,
            Labels = parsed.Labels ?? [],
            Assignees = parsed.Assignees ?? [],
            Reviewers = parsed.Reviewers ?? [],
            CheckRuns = parsed.CheckRuns ?? [],
            Commits = parsed.Commits ?? [],
            Failed = parsed.Failed ?? [],
        };
    }

    private static PullSnapshot Deserialize(Row row) => Deserialize(row.Snapshot, row.Provider, row.Host);

    private async Task<Row?> RowAsync(string ticketId, string branch, CancellationToken ct)
    {
        using var connection = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await connection.QuerySingleOrDefaultAsync<Row>(
            Rows + " WHERE ticket_id=@ticketId AND branch=@branch",
            new { ticketId, branch }).ConfigureAwait(false);
    }

    internal static bool HasRunningChecks(PullSnapshot snapshot) =>
        snapshot.Checks is "Running" or "Pending"
        || snapshot.CheckRuns.Any(c => c.Status is "Running" or "Pending");

    internal static long? ComputeNextPoll(PullSnapshot result, long failures, long nowMs)
    {
        if (result.Error is null && result.State is "Closed" or "Merged")
        {
            return null;
        }

        if (result.Error is null && HasRunningChecks(result))
        {
            return nowMs + RunningPollMs;
        }

        return nowMs + (DefaultPollMs << (int)failures);
    }

    public async Task<PullSnapshot> SaveSnapshotAsync(
        string ticketId,
        string projectId,
        string branch,
        RemoteTarget remote,
        PullSnapshot snapshot,
        CancellationToken ct)
    {
        await _commands.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var normalized = snapshot with
            {
                Provider = remote.Provider,
                Host = remote.Host,
                Repository = remote.Repository,
                Branch = branch,
            };
            var row = await RowAsync(ticketId, branch, ct).ConfigureAwait(false);
            var json = JsonSerializer.Serialize(normalized);
            var changed = row?.Snapshot != json;
            var next = ComputeNextPoll(normalized, 0, Now);

            await PersistAsync(ticketId, projectId, branch, remote, json, 0, next, changed, ct).ConfigureAwait(false);
            WakeLoop();
            return normalized;
        }
        finally
        {
            _commands.Release();
        }
    }

    public Task<PullSnapshot?> RefreshAsync(
        string ticketId,
        string projectId,
        string branch,
        string repository,
        bool create,
        string? title,
        bool scheduled,
        CancellationToken ct) =>
        RefreshAsync(
            ticketId,
            projectId,
            branch,
            new RemoteTarget("github", "github.com", repository),
            create,
            title,
            null,
            scheduled,
            ct);

    public async Task<PullSnapshot?> RefreshAsync(
        string ticketId,
        string projectId,
        string branch,
        RemoteTarget remote,
        bool create,
        string? title,
        string? targetBranch,
        bool scheduled,
        CancellationToken ct)
    {
        await _commands.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var row = await RowAsync(ticketId, branch, ct).ConfigureAwait(false);
            if (scheduled && (row?.NextPoll is not long due || due > Now || row.Repository != remote.Repository))
            {
                return null;
            }

            var previous = row?.Repository == remote.Repository && string.Equals(row.Provider, remote.Provider, StringComparison.OrdinalIgnoreCase)
                ? Deserialize(row)
                : new PullSnapshot(remote.Repository, branch)
                {
                    Provider = remote.Provider,
                    Host = remote.Host,
                };
            var failures = 0L;
            PullSnapshot result;

            try
            {
                var provider = providers.Get(remote.Provider);
                result = await provider.FetchAsync(remote, previous, ct).ConfigureAwait(false);
                if (create && result.Number is null)
                {
                    var input = new CreatePullRequestInput(
                        branch,
                        string.IsNullOrWhiteSpace(targetBranch) ? "main" : targetBranch,
                        string.IsNullOrWhiteSpace(title) ? branch : title,
                        "",
                        Draft: true);
                    result = await provider.CreateAsync(remote, input, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is GitOperationException or JsonException or InvalidOperationException or
                KeyNotFoundException or System.ComponentModel.Win32Exception or IOException)
            {
                failures = Math.Min((row?.Failures ?? 0) + 1, 5);
                var cliName = remote.Provider == "gitlab" ? "GitLab CLI (glab)" : "GitHub CLI (gh)";
                result = previous with
                {
                    Error = ex is GitOperationException ? ex.Message : $"Unable to read the {cliName} response. Check CLI authentication and refresh.",
                    Checks = "Unknown",
                    Failed = [],
                };
            }

            var json = JsonSerializer.Serialize(result);
            var changed = row?.Snapshot != json;
            var next = ComputeNextPoll(result, failures, Now);

            await PersistAsync(ticketId, projectId, branch, remote, json, failures, next, changed, ct).ConfigureAwait(false);
            if (!scheduled)
            {
                WakeLoop();
            }

            return result;
        }
        finally
        {
            _commands.Release();
        }
    }

    private async Task PersistAsync(
        string ticketId,
        string projectId,
        string branch,
        RemoteTarget remote,
        string json,
        long failures,
        long? next,
        bool changed,
        CancellationToken ct)
    {
        await db.WriteAsync(async (connection, tx) =>
        {
            await connection.ExecuteAsync("""
                INSERT INTO ticket_pull_requests(ticket_id, project_id, branch, repository, provider, host, snapshot, failures, next_poll)
                VALUES (@ticketId, @projectId, @branch, @repository, @provider, @host, @json, @failures, @next)
                ON CONFLICT(ticket_id, branch) DO UPDATE SET
                    repository = excluded.repository,
                    provider = excluded.provider,
                    host = excluded.host,
                    snapshot = excluded.snapshot,
                    failures = excluded.failures,
                    next_poll = excluded.next_poll
                """, new
            {
                ticketId,
                projectId,
                branch,
                repository = remote.Repository,
                provider = remote.Provider,
                host = remote.Host,
                json,
                failures,
                next,
            }, tx).ConfigureAwait(false);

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
    }

    private void WakeLoop()
    {
        if (_wake.CurrentCount == 0)
        {
            try
            {
                _wake.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already signaled.
            }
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
                    var remote = new RemoteTarget(row.Provider, row.Host, row.Repository);
                    await RefreshAsync(row.TicketId, row.ProjectId, row.Branch, remote, false, null, null, true, stoppingToken).ConfigureAwait(false);
                }

                using var reader = await db.OpenReadAsync(stoppingToken).ConfigureAwait(false);
                var next = await reader.ExecuteScalarAsync<long?>("SELECT min(next_poll) FROM ticket_pull_requests WHERE next_poll IS NOT NULL")
                    .ConfigureAwait(false);
                if (next.HasValue)
                {
                    delay = TimeSpan.FromMilliseconds(Math.Clamp(next.Value - Now, 1, DefaultPollMs));
                }
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex)
            {
                log.LogWarning("Pull request tracking will retry after database error {Code}.", ex.SqliteErrorCode);
            }

            try
            {
                await _wake.WaitAsync(delay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public override void Dispose()
    {
        _commands.Dispose();
        _wake.Dispose();
        base.Dispose();
    }
}
