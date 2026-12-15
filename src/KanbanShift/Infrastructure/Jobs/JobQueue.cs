using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Infrastructure.Jobs;

public sealed record Job(string Id, string Kind, string PayloadJson, long Attempts, long MaxAttempts)
{
    public T Payload<T>() => JsonSerializer.Deserialize<T>(PayloadJson, EventEnvelope.Json)!;
}

/// <summary>Handler for one job kind. Must be idempotent: a job can run again after a crash.</summary>
public interface IJobHandler
{
    string Kind { get; }
    int MaxConcurrency => 1;
    Task HandleAsync(Job job, CancellationToken ct);
}

public sealed class JobSignal : IDisposable
{
    private readonly OutboxSignal _inner = new();
    public void Notify() => _inner.Notify();
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _inner.WaitAsync(timeout, ct);
    public void Dispose() => _inner.Dispose();
}

/// <summary>P-5: persistent job queue in SQLite with dedupe key, run_after, attempts and exponential backoff.</summary>
public sealed class JobQueue(SqliteDatabase db, JobSignal signal, TimeProvider time)
{
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(10);

    /// <returns>The new job id, or null when an active job with the same dedupe key already exists.</returns>
    public async Task<string?> EnqueueAsync<T>(string kind, T payload, string? dedupeKey = null, TimeSpan? delay = null,
        int maxAttempts = 5, CancellationToken ct = default)
    {
        var id = await db.WriteAsync((c, tx) => EnqueueAsync(c, tx, kind, payload, dedupeKey, delay, maxAttempts, ct), ct).ConfigureAwait(false);
        if (id is not null)
        {
            signal.Notify();
        }

        return id;
    }

    /// <summary>Enqueue inside the caller's transaction (atomic with business state).</summary>
    public async Task<string?> EnqueueAsync<T>(SqliteConnection c, SqliteTransaction tx, string kind, T payload, string? dedupeKey = null,
        TimeSpan? delay = null, int maxAttempts = 5, CancellationToken ct = default)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var id = Ulid.NewUlid(time.GetUtcNow());
        var inserted = await c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO jobs(id, kind, payload_json, dedupe_key, status, run_after, max_attempts, created_at)
            VALUES (@id, @kind, @payload, @dedupeKey, 'pending', @runAfter, @maxAttempts, @now)
            ON CONFLICT DO NOTHING
            """,
            new
            {
                id,
                kind,
                payload = JsonSerializer.Serialize(payload, EventEnvelope.Json),
                dedupeKey,
                runAfter = now + (long)(delay ?? TimeSpan.Zero).TotalMilliseconds,
                maxAttempts,
                now
            },
            tx, cancellationToken: ct)).ConfigureAwait(false);
        return inserted == 1 ? id : null;
    }

    internal async Task<Job?> ClaimAsync(IReadOnlyCollection<string> kinds, TimeSpan lease, CancellationToken ct)
    {
        if (kinds.Count == 0)
        {
            return null;
        }

        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        return await db.WriteAsync((c, tx) => c.QuerySingleOrDefaultAsync<Job>(new CommandDefinition(
            """
            UPDATE jobs SET status = 'running', attempts = attempts + 1, locked_until = @lockedUntil
            WHERE id = (SELECT id FROM jobs WHERE status = 'pending' AND run_after <= @now AND kind IN @kinds
                        ORDER BY run_after, id LIMIT 1)
            RETURNING id AS Id, kind AS Kind, payload_json AS PayloadJson, attempts AS Attempts, max_attempts AS MaxAttempts
            """,
            new
            {
                now,
                lockedUntil = now + (long)lease.TotalMilliseconds,
                kinds
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
    }

    internal Task CompleteAsync(string id, CancellationToken ct) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE jobs SET status = 'succeeded', locked_until = NULL, last_error = NULL, finished_at = @now WHERE id = @id",
            new
            {
                id,
                now = time.GetUtcNow().ToUnixTimeMilliseconds()
            }, tx, cancellationToken: ct)), ct);

    internal Task FailAsync(Job job, string error, CancellationToken ct)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var final = job.Attempts >= job.MaxAttempts;
        return db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            UPDATE jobs SET status = @status, locked_until = NULL, last_error = @error, run_after = @runAfter,
                            finished_at = CASE WHEN @final THEN @now ELSE NULL END
            WHERE id = @id
            """,
            new
            {
                id = job.Id,
                status = final ? "failed" : "pending",
                error,
                final,
                now,
                runAfter = now + (long)Backoff(job.Attempts).TotalMilliseconds
            }, tx, cancellationToken: ct)), ct);
    }

    /// <summary>attempt 1 → 2s, 2 → 4s, 3 → 8s … capped at 10 minutes.</summary>
    public static TimeSpan Backoff(long attempts) =>
        TimeSpan.FromMilliseconds(Math.Min(MaxBackoff.TotalMilliseconds, 1000 * Math.Pow(2, Math.Clamp(attempts, 1, 30))));

    /// <summary>Startup recovery (D9): jobs left 'running' by a previous process go back to 'pending'.</summary>
    public Task<int> RecoverAbandonedAsync(CancellationToken ct = default) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE jobs SET status = 'pending', locked_until = NULL WHERE status = 'running'", transaction: tx, cancellationToken: ct)), ct);
}
