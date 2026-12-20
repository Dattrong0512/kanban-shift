using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Jobs;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanShift.Tests;

public class MigrationTests
{
    [Fact]
    public async Task Migrations_are_idempotent_and_enable_wal()
    {
        await using var t = new TestDb();
        var runner = new MigrationRunner(t.Db);
        var first = await runner.MigrateAsync();
        var second = await runner.MigrateAsync();
        Assert.Contains(1, first);
        Assert.Empty(second);

        await using var c = await t.Db.OpenReadAsync();
        Assert.Equal("wal", await c.ExecuteScalarAsync<string>("PRAGMA journal_mode"));
        Assert.Equal(1, await c.ExecuteScalarAsync<long>("PRAGMA foreign_keys"));
        foreach (var table in new[] { "events", "outbox", "jobs", "processes", "execution_logs", "schema_migrations" })
        {
            Assert.Equal(1, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM sqlite_master WHERE type='table' AND name=@table", new
            {
                table
            }));
        }
    }

    [Fact]
    public async Task Modified_applied_migration_stops_startup()
    {
        await using var t = new TestDb();
        var runner = new MigrationRunner(t.Db);
        var original = MigrationRunner.LoadEmbedded();
        await runner.MigrateAsync(original);
        var tampered = original.Select(m => m.Version == 1 ? m with { Checksum = MigrationRunner.Checksum(m.Sql + "-- edited\n") } : m).ToList();
        await Assert.ThrowsAsync<MigrationChecksumException>(() => runner.MigrateAsync(tampered));
    }

    [Fact]
    public async Task Failed_migration_rolls_back_and_is_not_recorded()
    {
        await using var t = new TestDb();
        var runner = new MigrationRunner(t.Db);
        var bad = new Migration(9001, "broken", "CREATE TABLE ok_part(x INTEGER); THIS IS NOT SQL;", "x");
        await Assert.ThrowsAnyAsync<Exception>(() => runner.MigrateAsync([bad]));
        await using var c = await t.Db.OpenReadAsync();
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM sqlite_master WHERE name='ok_part'"));
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM schema_migrations WHERE version=9001"));
    }

    [Fact]
    public async Task Embedded_migrations_are_numbered_without_gaps()
    {
        var versions = MigrationRunner.LoadEmbedded().Select(m => m.Version).ToList();
        Assert.Equal(Enumerable.Range(1, versions.Count), versions);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Upgrading_through_migrations_0022_and_0023_adds_delta_and_waiting_columns()
    {
        await using var t = new TestDb();
        var runner = new MigrationRunner(t.Db);
        var all = MigrationRunner.LoadEmbedded();
        var through21 = all.Where(m => m.Version <= 21).ToList();

        Assert.Equal(21, (await runner.MigrateAsync(through21)).Count);
        var upgraded = await runner.MigrateAsync(all);
        Assert.Contains(22, upgraded);
        Assert.Contains(23, upgraded);
        Assert.Empty(await runner.MigrateAsync(all));

        await using var r = await t.Db.OpenReadAsync();
        var stepRunCols = (await r.QueryAsync<string>("SELECT name FROM pragma_table_info('step_runs')")).ToHashSet(StringComparer.Ordinal);
        var workflowCols = (await r.QueryAsync<string>("SELECT name FROM pragma_table_info('ticket_workflow')")).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("brief_sections_json", stepRunCols);
        Assert.Contains("brief_delta", stepRunCols);
        Assert.Contains("waiting", workflowCols);
        Assert.Contains("waiting_detail", workflowCols);
    }

    [Fact]
    public async Task Upgrading_through_migration_0025_drops_opencode_and_preserves_other_sessions()
    {
        await using var t = new TestDb();
        var runner = new MigrationRunner(t.Db);
        var all = MigrationRunner.LoadEmbedded();
        var through24 = all.Where(m => m.Version <= 24).ToList();

        Assert.Equal(24, (await runner.MigrateAsync(through24)).Count);

        await t.Db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(
                """
                INSERT INTO ticket_workflow(ticket_id, project_id, col, substate, updated_at)
                VALUES ('t1', 'p1', 'explain', 'idle', 1);
                INSERT INTO agent_sessions(id, project_id, ticket_id, provider_kind, mode, workspace_path, status, created_at, queued_at)
                VALUES
                    ('s-claude', 'p1', 't1', 'claudeCode', 'ask', 'C:\repo', 'completed', 1, 1),
                    ('s-codex',  'p1', 't1', 'codex',      'ask', 'C:\repo', 'completed', 2, 2),
                    ('s-gemini', 'p1', 't1', 'geminiCli',  'ask', 'C:\repo', 'completed', 3, 3),
                    ('s-oc',     'p1', 't1', 'openCode',   'ask', 'C:\repo', 'completed', 4, 4);
                INSERT INTO session_messages(id, session_id, seq_first, seq_last, role, content, status, created_at)
                VALUES
                    ('m-claude', 's-claude', 1, 1, 'user', 'hi', 'complete', 1),
                    ('m-oc',     's-oc',     1, 1, 'user', 'hi', 'complete', 4);
                INSERT INTO session_events(session_id, seq, type, payload_json, at)
                VALUES
                    ('s-gemini', 1, 'started', '{}', 3),
                    ('s-oc',     1, 'started', '{}', 4);
                INSERT INTO approval_requests(id, session_id, ticket_id, request_id, tool_name, payload_json, status, created_at)
                VALUES
                    ('a-codex', 's-codex', 't1', 'r1', 'shell', '{}', 'allowed', 2),
                    ('a-oc',    's-oc',    't1', 'r1', 'bash',  '{}', 'denied',  4);
                INSERT INTO workspace_leases(workspace, holder_kind, holder_id, ticket_id, process_id, process_started_at, acquired_at)
                VALUES
                    ('C:\repo\a', 'session', 's-claude', 't1', 100, 1, 1),
                    ('C:\repo\b', 'session', 's-oc',     't1', 100, 1, 4);
                INSERT INTO step_runs(id, ticket_id, step, attempt, revision, ticket_version, status, session_id, started_at)
                VALUES
                    ('sr-claude', 't1', 'explain', 1, 1, 1, 'succeeded', 's-claude', 1),
                    ('sr-oc',     't1', 'explain', 2, 1, 1, 'failed',    's-oc',     4);
                """, transaction: tx);
        });

        var upgraded = await runner.MigrateAsync(all);
        Assert.Contains(25, upgraded);
        Assert.Empty(await runner.MigrateAsync(all));

        await using var r = await t.Db.OpenReadAsync();
        Assert.Empty(await r.QueryAsync<dynamic>("PRAGMA foreign_key_check"));

        var providers = (await r.QueryAsync<string>("SELECT id FROM agent_sessions ORDER BY created_at")).ToList();
        Assert.Equal(["s-claude", "s-codex", "s-gemini"], providers);
        Assert.Equal(1, await r.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM session_messages WHERE session_id = 's-claude'"));
        Assert.Equal(0, await r.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM session_messages WHERE session_id = 's-oc'"));
        Assert.Equal(1, await r.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM session_events WHERE session_id = 's-gemini'"));
        Assert.Equal(0, await r.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM session_events WHERE session_id = 's-oc'"));
        Assert.Equal(1, await r.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM approval_requests WHERE session_id = 's-codex'"));
        Assert.Equal(0, await r.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM approval_requests WHERE session_id = 's-oc'"));
        Assert.Equal(1, await r.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM workspace_leases WHERE holder_id = 's-claude'"));
        Assert.Equal(0, await r.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM workspace_leases WHERE holder_id = 's-oc'"));
        Assert.Equal("s-claude", await r.ExecuteScalarAsync<string?>("SELECT session_id FROM step_runs WHERE id = 'sr-claude'"));
        Assert.Null(await r.ExecuteScalarAsync<string?>("SELECT session_id FROM step_runs WHERE id = 'sr-oc'"));

        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => t.Db.WriteAsync((c, tx) =>
            c.ExecuteAsync(
                """
                INSERT INTO agent_sessions(id, project_id, ticket_id, provider_kind, mode, workspace_path, status, created_at, queued_at)
                VALUES ('s-new-oc', 'p1', 't1', 'openCode', 'ask', 'C:\repo', 'queued', 5, 5)
                """, transaction: tx)));
    }

    [Fact]
    public async Task Upgrading_through_migration_0026_adds_approval_modes_and_preserves_sessions()
    {
        await using var t = new TestDb();
        var runner = new MigrationRunner(t.Db);
        var all = MigrationRunner.LoadEmbedded();
        var before26 = all.Where(m => m.Version < 26).ToList();

        Assert.Equal(25, (await runner.MigrateAsync(before26)).Count);

        await t.Db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(
                """
                INSERT INTO agent_sessions(id, project_id, ticket_id, provider_kind, mode, workspace_path, status, last_seq, created_at, queued_at)
                VALUES
                    ('s-ask', 'p1', 't1', 'claudeCode', 'ask', 'C:\repo', 'completed', 1, 100, 100),
                    ('s-rev', 'p1', 't1', 'codex', 'review', 'C:\repo', 'completed', 1, 101, 101),
                    ('s-write', 'p1', 't1', 'claudeCode', 'write', 'C:\repo', 'completed', 1, 102, 102)
                """, transaction: tx);
        });

        var upgraded = await runner.MigrateAsync(all);
        Assert.Contains(26, upgraded);
        Assert.Empty(await runner.MigrateAsync(all));

        await using var r = await t.Db.OpenReadAsync();
        Assert.Equal(1, await r.ExecuteScalarAsync<long>("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='project_provider_approvals'"));
        var approvalCols = (await r.QueryAsync<string>("SELECT name FROM pragma_table_info('project_provider_approvals')")).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("project_id", approvalCols);
        Assert.Contains("provider_kind", approvalCols);
        Assert.Contains("approval_mode", approvalCols);
        Assert.Contains("full_access_confirmed_at", approvalCols);
        Assert.Contains("updated_at", approvalCols);

        var sessionCols = (await r.QueryAsync<string>("SELECT name FROM pragma_table_info('agent_sessions')")).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("approval_mode", sessionCols);

        var modes = (await r.QueryAsync<(string Id, string Approval_Mode)>("SELECT id, approval_mode FROM agent_sessions"))
            .ToDictionary(x => x.Id, x => x.Approval_Mode);
        Assert.Equal("readOnly", modes["s-ask"]);
        Assert.Equal("readOnly", modes["s-rev"]);
        Assert.Equal("ask", modes["s-write"]);
    }

    [Fact]
    public async Task Writer_gate_serializes_concurrent_writes()
    {
        await using var t = await TestDb.CreateAsync();
        await Task.WhenAll(Enumerable.Range(0, 200).Select(i => t.Db.WriteAsync((c, tx) =>
            c.ExecuteAsync("INSERT INTO execution_logs(scope, level, message, at) VALUES ('t', 'info', @m, 0)", new
            {
                m = $"m{i}"
            }, tx))));
        await using var r = await t.Db.OpenReadAsync();
        Assert.Equal(200, await r.ExecuteScalarAsync<long>("SELECT count(*) FROM execution_logs"));
    }
}

public class OutboxTests
{
    private sealed class Recorder(Func<EventEnvelope, Task>? onHandle = null) : IEventHandler
    {
        public List<EventEnvelope> Seen { get; } = [];
        public bool CanHandle(string eventType) => eventType.StartsWith("Test", StringComparison.Ordinal);
        public async Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
        {
            if (onHandle is not null)
            {
                await onHandle(envelope);
            }

            Seen.Add(envelope);
        }
    }

    private static OutboxDispatcher Dispatcher(SqliteDatabase db, params IEventHandler[] handlers) =>
        new(db, new OutboxSignal(), handlers, new SecretRedactor(), NullLogger<OutboxDispatcher>.Instance);

    [Fact]
    public async Task Event_written_with_state_is_delivered_once()
    {
        await using var t = await TestDb.CreateAsync();
        var rec = new Recorder();
        var e = EventEnvelope.Create("TestHappened", new
        {
            n = 1
        }, projectId: "P1");
        await t.Db.WriteAsync((c, tx) => EventStore.AppendAsync(c, tx, e));

        var d = Dispatcher(t.Db, rec);
        Assert.Equal(1, await d.DispatchPendingAsync(default));
        Assert.Equal(0, await d.DispatchPendingAsync(default));
        var seen = Assert.Single(rec.Seen);
        Assert.Equal(e.Id, seen.Id);
        Assert.Equal(1, seen.Payload.GetProperty("n").GetInt32());
    }

    [Fact]
    public async Task Rolled_back_transaction_leaves_no_event()
    {
        await using var t = await TestDb.CreateAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => t.Db.WriteAsync(async (c, tx) =>
        {
            await EventStore.AppendAsync(c, tx, EventEnvelope.Create("TestLost", new
            {
            }));
            throw new InvalidOperationException("business rule failed");
        }));
        await using var r = await t.Db.OpenReadAsync();
        Assert.Equal(0, await r.ExecuteScalarAsync<long>("SELECT count(*) FROM events"));
        Assert.Equal(0, await r.ExecuteScalarAsync<long>("SELECT count(*) FROM outbox"));
    }

    [Fact]
    public async Task Failing_handler_keeps_order_then_dead_letters()
    {
        await using var t = await TestDb.CreateAsync();
        var failing = new Recorder(e => e.Type == "TestBad" ? throw new InvalidOperationException("boom token=sk-ant-api03-SECRETSECRET") : Task.CompletedTask);
        await t.Db.WriteAsync(async (c, tx) =>
        {
            await EventStore.AppendAsync(c, tx, EventEnvelope.Create("TestBad", new
            {
            }));
            await EventStore.AppendAsync(c, tx, EventEnvelope.Create("TestGood", new
            {
            }));
        });
        var d = Dispatcher(t.Db, failing);
        for (var i = 0; i < OutboxDispatcher.MaxAttempts - 1; i++)
        {
            Assert.Equal(0, await d.DispatchPendingAsync(default));
            Assert.Empty(failing.Seen); // TestGood must wait behind TestBad
        }
        Assert.Equal(2, await d.DispatchPendingAsync(default)); // TestBad dead-lettered, TestGood delivered
        Assert.Equal("TestGood", Assert.Single(failing.Seen).Type);

        await using var r = await t.Db.OpenReadAsync();
        var err = await r.ExecuteScalarAsync<string>("SELECT last_error FROM outbox ORDER BY id LIMIT 1");
        Assert.StartsWith("DEAD:", err, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRETSECRET", err, StringComparison.Ordinal);
    }
}

public class JobQueueTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeMilliseconds(1_765_700_000_000);

    [Fact]
    public async Task Dedupe_key_allows_one_active_job()
    {
        await using var t = await TestDb.CreateAsync();
        var q = new JobQueue(t.Db, new JobSignal(), new ManualTime(T0));
        Assert.NotNull(await q.EnqueueAsync("k", new
        {
            a = 1
        }, dedupeKey: "ticket:1"));
        Assert.Null(await q.EnqueueAsync("k", new
        {
            a = 2
        }, dedupeKey: "ticket:1"));
        var job = await q.ClaimAsync(["k"], TimeSpan.FromMinutes(1), default);
        Assert.NotNull(job);
        await q.CompleteAsync(job!.Id, default);
        Assert.NotNull(await q.EnqueueAsync("k", new
        {
            a = 3
        }, dedupeKey: "ticket:1")); // finished → key free again
    }

    [Fact]
    public async Task Failure_backs_off_then_fails_permanently()
    {
        await using var t = await TestDb.CreateAsync();
        var time = new ManualTime(T0);
        var q = new JobQueue(t.Db, new JobSignal(), time);
        await q.EnqueueAsync("k", new
        {
        }, maxAttempts: 2);

        var j1 = await q.ClaimAsync(["k"], TimeSpan.FromMinutes(1), default);
        await q.FailAsync(j1!, "e1", default);
        Assert.Null(await q.ClaimAsync(["k"], TimeSpan.FromMinutes(1), default)); // backoff 2s not elapsed
        time.Advance(JobQueue.Backoff(1));
        var j2 = await q.ClaimAsync(["k"], TimeSpan.FromMinutes(1), default);
        Assert.Equal(2, j2!.Attempts);
        await q.FailAsync(j2, "e2", default);
        time.Advance(TimeSpan.FromHours(1));
        Assert.Null(await q.ClaimAsync(["k"], TimeSpan.FromMinutes(1), default));

        await using var r = await t.Db.OpenReadAsync();
        Assert.Equal("failed", await r.ExecuteScalarAsync<string>("SELECT status FROM jobs"));
    }

    [Fact]
    public async Task Running_jobs_from_a_crashed_process_are_recovered()
    {
        await using var t = await TestDb.CreateAsync();
        var q = new JobQueue(t.Db, new JobSignal(), new ManualTime(T0));
        await q.EnqueueAsync("k", new
        {
        });
        Assert.NotNull(await q.ClaimAsync(["k"], TimeSpan.FromMinutes(1), default));
        Assert.Equal(1, await q.RecoverAbandonedAsync());
        Assert.NotNull(await q.ClaimAsync(["k"], TimeSpan.FromMinutes(1), default));
    }

    [Fact]
    public void Backoff_doubles_and_is_capped()
    {
        Assert.Equal(TimeSpan.FromSeconds(2), JobQueue.Backoff(1));
        Assert.Equal(TimeSpan.FromSeconds(8), JobQueue.Backoff(3));
        Assert.Equal(JobQueue.MaxBackoff, JobQueue.Backoff(50));
    }

    private sealed class CountingHandler : IJobHandler
    {
        public string Kind => "count";
        public int Calls;
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task HandleAsync(Job job, CancellationToken ct)
        {
            Assert.Equal(7, job.Payload<JsonElement>().GetProperty("n").GetInt32());
            if (Interlocked.Increment(ref Calls) == 1)
            {
                Done.SetResult();
            }

            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Worker_runs_handler_and_marks_success()
    {
        await using var t = await TestDb.CreateAsync();
        var signal = new JobSignal();
        var q = new JobQueue(t.Db, signal, TimeProvider.System);
        var h = new CountingHandler();
        var worker = new JobWorker(q, signal, [h], new SecretRedactor(), NullLogger<JobWorker>.Instance);
        await worker.StartAsync(default);
        await q.EnqueueAsync("count", new
        {
            n = 7
        });
        await h.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);
        await worker.StopAsync(default);
        await using var r = await t.Db.OpenReadAsync();
        Assert.Equal("succeeded", await r.ExecuteScalarAsync<string>("SELECT status FROM jobs"));
    }
}
