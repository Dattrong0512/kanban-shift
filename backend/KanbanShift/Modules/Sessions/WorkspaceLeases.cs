using System.Diagnostics;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.Sessions;

/// <summary>D17 writer lease per workspace, in SQLite (<c>workspace_leases</c>, owned by Sessions).</summary>
internal sealed class WorkspaceLeases(SqliteDatabase db, TimeProvider time) : IWorkspaceLeases
{
    private static long _nextInstanceId;
    private static readonly int ProcessId = Environment.ProcessId;
    private static readonly long BaseProcessStartedAt = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;

    // Distinct per host instance so an in-process restart drops leases held by the stopped host, matching a real process restart.
    private readonly long _processStartedAt = BaseProcessStartedAt + Interlocked.Increment(ref _nextInstanceId);

    public event Action? Released;

    /// <summary>Lease rows of any other KanbanShift process or stopped host instance are stale (single instance, D12).</summary>
    public Task<int> RecoverAsync(CancellationToken ct = default) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "DELETE FROM workspace_leases WHERE process_id != @pid OR process_started_at != @started", new
            {
                pid = ProcessId,
                started = _processStartedAt,
            }, tx, cancellationToken: ct)), ct);

    public async Task<WorkspaceLeaseHolder?> TryAcquireAsync(string workspace, string holderKind, string holderId, string? ticketId, CancellationToken ct = default)
    {
        var key = Key(workspace);
        return await db.WriteAsync(async (c, tx) =>
        {
            var current = await ReadAsync(c, tx, key, ct).ConfigureAwait(false);
            if (current is not null)
            {
                return current.HolderId == holderId ? null : current;
            }

            try
            {
                await c.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO workspace_leases(workspace, holder_kind, holder_id, ticket_id, process_id, process_started_at, acquired_at)
                    VALUES (@key, @holderKind, @holderId, @ticketId, @pid, @started, @now)
                    """, new
                    {
                        key,
                        holderKind,
                        holderId,
                        ticketId,
                        pid = ProcessId,
                        started = _processStartedAt,
                        now = time.GetUtcNow().ToUnixTimeMilliseconds(),
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                return null;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                // The same holder already leases another workspace: one lease per holder.
                return await ReadAsync(c, tx, key, ct).ConfigureAwait(false)
                       ?? new WorkspaceLeaseHolder(key, holderKind, holderId, ticketId, 0);
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task ReleaseAsync(string holderId, CancellationToken ct = default)
    {
        var released = await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "DELETE FROM workspace_leases WHERE holder_id = @holderId", new
            {
                holderId,
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
        if (released > 0)
        {
            Released?.Invoke();
        }
    }

    public Task<bool> TransferAsync(string workspace, string fromHolderId, string toHolderId, string? ticketId, CancellationToken ct = default)
    {
        var key = Key(workspace);
        return db.WriteAsync(async (c, tx) =>
        {
            var updated = await c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE workspace_leases
                SET holder_id = @toHolderId, ticket_id = COALESCE(@ticketId, ticket_id),
                    process_id = @pid, process_started_at = @started, acquired_at = @now
                WHERE workspace = @key AND holder_id = @fromHolderId
                """, new
                {
                    key,
                    fromHolderId,
                    toHolderId,
                    ticketId,
                    pid = ProcessId,
                    started = _processStartedAt,
                    now = time.GetUtcNow().ToUnixTimeMilliseconds(),
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            return updated == 1;
        }, ct);
    }

    public async Task<WorkspaceLeaseHolder?> HolderAsync(string workspace, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await ReadAsync(c, null, Key(workspace), ct).ConfigureAwait(false);
    }

    /// <summary>Full path, no trailing separator, case-insensitive (Windows).</summary>
    internal static string Key(string workspace) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)).ToLowerInvariant();

    private static async Task<WorkspaceLeaseHolder?> ReadAsync(SqliteConnection c, SqliteTransaction? tx, string key, CancellationToken ct)
    {
        var row = await c.QuerySingleOrDefaultAsync<Row>(
            new CommandDefinition("SELECT workspace, holder_kind, holder_id, ticket_id, acquired_at FROM workspace_leases WHERE workspace = @key", new
            {
                key,
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
        return row is null ? null : new WorkspaceLeaseHolder(row.Workspace, row.Holder_Kind, row.Holder_Id, row.Ticket_Id, row.Acquired_At);
    }

    private sealed record Row(string Workspace, string Holder_Kind, string Holder_Id, string? Ticket_Id, long Acquired_At);
}
