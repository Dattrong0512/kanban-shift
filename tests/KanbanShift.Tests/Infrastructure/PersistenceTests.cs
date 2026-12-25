using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Events;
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
    public async Task Upgrading_through_migration_0048_keeps_only_the_current_plan_of_each_ticket()
    {
        await using var t = new TestDb();
        var runner = new MigrationRunner(t.Db);
        var all = MigrationRunner.LoadEmbedded();
        await runner.MigrateAsync(all.Where(m => m.Version <= 47).ToList());
        await t.Db.WriteAsync((c, tx) => c.ExecuteAsync(
            """
            INSERT INTO ticket_workflow(ticket_id, project_id, col, substate, revision, updated_at)
            VALUES ('many', 'p', 'planReview', 'idle', 2, 1), ('one', 'p', 'planReview', 'idle', 1, 1);
            INSERT INTO plans(id, ticket_id, ticket_version, version, markdown, ac_mapping_json, hash, status, created_by, created_at)
            VALUES ('m1', 'many', 1, 1, 'a', '[]', 'h', 'superseded', 'agent', 1), ('m2', 'many', 1, 2, 'b', '[]', 'h', 'approved', 'agent', 2),
                ('m3', 'many', 1, 3, 'c', '[]', 'h', 'superseded', 'agent', 3), ('m4', 'many', 1, 4, 'd', '[]', 'h', 'draft', 'agent', 4),
                ('o1', 'one', 1, 1, 'a', '[]', 'h', 'approved', 'agent', 1);
            INSERT INTO step_runs(id, ticket_id, step, attempt, revision, ticket_version, plan_version, status, started_at)
            VALUES ('s1', 'many', 'planReview', 1, 1, 1, 1, 'rejected', 1), ('s2', 'many', 'planReview', 1, 2, 1, 2, 'rejected', 2),
                ('s3', 'many', 'planReview', 2, 2, 1, 3, 'rejected', 3), ('s4', 'many', 'codeReview', 1, 1, 1, 1, 'succeeded', 4),
                ('s5', 'one', 'planReview', 1, 1, 1, 1, 'succeeded', 5), ('s6', 'many', 'planReview', 3, 2, 1, 3, 'rejected', 6);
            INSERT INTO review_results(id, step_run_id, ticket_id, kind, revision, ticket_version, plan_version, effective, answers_json, created_at)
            VALUES ('old-revision', 's1', 'many', 'plan', 1, 1, 1, 'rejected', '[]', 1), ('answered', 's2', 'many', 'plan', 2, 1, 2, 'rejected', '[]', 2),
                ('replaced', 's3', 'many', 'plan', 2, 1, 3, 'rejected', NULL, 3), ('code', 's4', 'many', 'code', 1, 1, 1, 'passed', NULL, 4),
                ('only', 's5', 'one', 'plan', 1, 1, 1, 'passed', NULL, 5), ('last-verdict', 's6', 'many', 'plan', 2, 1, 3, 'rejected', NULL, 6);
            INSERT INTO finding_marks(review_id, finding_id, resolved_at) VALUES ('old-revision', 'F-1', 1);
            """, transaction: tx));

        Assert.Contains(48, await runner.MigrateAsync(all));

        await using var r = await t.Db.OpenReadAsync();
        Assert.Equal(["m4", "o1"], await r.QueryAsync<string>("SELECT id FROM plans ORDER BY id"));
        Assert.Equal(["answered", "code", "last-verdict", "only"], await r.QueryAsync<string>("SELECT id FROM review_results ORDER BY id"));
        Assert.Equal(0, await r.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM finding_marks"));
        Assert.Equal(6, await r.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM step_runs"));
    }

    [Fact]
    public async Task Tickets_in_the_old_plan_review_step_wait_in_plan_and_lose_nothing()
    {
        await using var t = new TestDb();
        var runner = new MigrationRunner(t.Db);
        var all = MigrationRunner.LoadEmbedded();
        await runner.MigrateAsync(all.Where(m => m.Version <= 62).ToList());
        await t.Db.WriteAsync((c, tx) => c.ExecuteAsync(
            """
            INSERT INTO ticket_workflow(ticket_id, project_id, col, substate, reason, revision, updated_at, skipped_steps) VALUES
                ('running', 'p', 'planReview', 'running', NULL, 1, 1, 0), ('approve', 'p', 'planReview', 'awaitingUser', 'approveImplementation', 1, 1, 0),
                ('question', 'p', 'planReview', 'awaitingUser', 'reviewQuestion', 1, 1, 0), ('no-plan', 'p', 'planReview', 'blocked', 'stepFailed', 1, 1, 0),
                ('coding', 'p', 'implement', 'running', NULL, 1, 1, 7);
            INSERT INTO plans(id, ticket_id, ticket_version, version, markdown, ac_mapping_json, hash, status, created_by, created_at) VALUES
                ('p1', 'running', 1, 1, 'a', '[]', 'h', 'draft', 'agent', 1), ('p2', 'approve', 1, 2, 'b', '[]', 'h', 'approved', 'agent', 2),
                ('p3', 'question', 1, 1, 'c', '[]', 'h', 'draft', 'agent', 3);
            INSERT INTO step_runs(id, ticket_id, step, attempt, revision, ticket_version, plan_version, status, started_at)
            VALUES ('s1', 'running', 'planReview', 1, 1, 1, 1, 'running', 1);
            """, transaction: tx));

        await runner.MigrateAsync(all);

        await using var r = await t.Db.OpenReadAsync();
        Assert.Equal(["approve plan awaitingUser approveImplementation 0", "coding implement running  3", "no-plan plan interrupted appRestarted 0",
                "question plan awaitingUser reviewQuestion 0", "running plan awaitingUser approveImplementation 0"],
            await r.QueryAsync<string>("SELECT ticket_id || ' ' || col || ' ' || substate || ' ' || COALESCE(reason, '') || ' ' || skipped_steps FROM ticket_workflow ORDER BY ticket_id"));
        Assert.Equal(["p1 approved", "p2 approved", "p3 draft"], await r.QueryAsync<string>("SELECT id || ' ' || status FROM plans ORDER BY id"));
        Assert.Equal("interrupted", await r.ExecuteScalarAsync<string>("SELECT status FROM step_runs WHERE id = 's1'"));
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
    public async Task Upgrading_through_migration_0062_keeps_tickets_runs_sessions_and_usage_without_a_team()
    {
        await using var t = new TestDb();
        var runner = new MigrationRunner(t.Db);
        var all = MigrationRunner.LoadEmbedded();

        await runner.MigrateAsync([.. all.Where(m => m.Version < 62)]);
        await t.Db.WriteAsync((c, tx) => c.ExecuteAsync(
            """
            INSERT INTO ticket_workflow(ticket_id, project_id, col, substate, updated_at) VALUES ('t1', 'p1', 'codeReview', 'running', 1);
            INSERT INTO agent_sessions(id, project_id, ticket_id, provider_kind, mode, workspace_path, status, last_seq, created_at, queued_at)
            VALUES ('s1', 'p1', 't1', 'claudeCode', 'write', 'C:\repo', 'completed', 1, 1, 1);
            INSERT INTO step_runs(id, ticket_id, step, attempt, revision, ticket_version, status, session_id, started_at)
            VALUES ('r1', 't1', 'implement', 1, 1, 1, 'succeeded', 's1', 1);
            """, transaction: tx));

        Assert.Contains(62, await runner.MigrateAsync(all));
        Assert.Empty(await runner.MigrateAsync(all));

        await using var r = await t.Db.OpenReadAsync();
        Assert.Equal((null, null, null), await r.QuerySingleAsync<(string?, string?, string?)>("SELECT phase, snapshot_commit, team_state_json FROM step_runs WHERE id = 'r1'"));
        Assert.Equal((null, null, null), await r.QuerySingleAsync<(string?, string?, string?)>("SELECT step_group, agent_label, agent_role FROM agent_sessions WHERE id = 's1'"));
        Assert.Null(await r.ExecuteScalarAsync<string?>("SELECT team_json FROM ticket_workflow WHERE ticket_id = 't1'"));
        Assert.Equal(0, await r.ExecuteScalarAsync<long>("SELECT count(*) FROM step_agents"));
        Assert.Contains("agent_role", await r.QueryAsync<string>("SELECT name FROM pragma_table_info('usage_turns')"));

        // An agent goes with its run, and a session belongs to one agent only.
        const string Agent = "INSERT INTO step_agents(id, step_run_id, ticket_id, role, position, attempt, label, agent_json, status, session_id, started_at) ";
        await t.Db.WriteAsync((c, tx) => c.ExecuteAsync(Agent + "VALUES ('a1', 'r1', 't1', 'worker', 1, 1, 'API', '{}', 'running', 's2', 1)", transaction: tx));
        foreach (var refused in new[]
                 {
                     "VALUES ('a2', 'r1', 't1', 'worker', 1, 1, 'API', '{}', 'running', 's3', 1)",
                     "VALUES ('a3', 'r1', 't1', 'worker', 2, 1, 'Web', '{}', 'running', 's2', 1)",
                     "VALUES ('a4', 'r1', 't1', 'planner', 1, 1, 'Plan', '{}', 'running', 's4', 1)",
                 })
        {
            await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => t.Db.WriteAsync((c, tx) => c.ExecuteAsync(Agent + refused, transaction: tx)));
        }

        await t.Db.WriteAsync((c, tx) => c.ExecuteAsync("DELETE FROM ticket_workflow WHERE ticket_id = 't1'", transaction: tx));
        await using var after = await t.Db.OpenReadAsync();
        Assert.Equal(0, await after.ExecuteScalarAsync<long>("SELECT count(*) FROM step_agents"));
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

    private sealed class FailsUntilRepaired : IEventHandler
    {
        internal bool Repaired;
        internal int Delivered;
        public bool CanHandle(string type) => true;
        public Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
        {
            if (!Repaired)
            {
                throw new InvalidOperationException("unavailable");
            }
            Delivered++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Concurrent_retries_resume_at_the_failed_handler_after_restart()
    {
        await using var t = await TestDb.CreateAsync();
        var completed = new Recorder();
        var repaired = new FailsUntilRepaired();
        var dispatcher = Dispatcher(t.Db, completed, repaired);
        using var signal = new OutboxSignal();
        var store = new OutboxMaintenance(t.Db, signal);
        await t.Db.WriteAsync((c, tx) => EventStore.AppendAsync(c, tx, EventEnvelope.Create("TestRetry", new { })));
        for (var attempt = 0; attempt < OutboxDispatcher.MaxAttempts; attempt++)
        {
            await dispatcher.DispatchPendingAsync(default);
        }

        var dead = Assert.Single(await store.ListAsync(0, default));
        Assert.Contains("unavailable", dead.Error, StringComparison.Ordinal);
        Assert.Equal(0, await OutboxMaintenance.CleanAsync(t.Db, long.MaxValue, 10, default));
        await Task.WhenAll(store.RetryAsync(dead.Id, default), store.RetryAsync(dead.Id, default));
        repaired.Repaired = true;
        Assert.Equal(1, await Dispatcher(t.Db, completed, repaired).DispatchPendingAsync(default));
        Assert.Single(completed.Seen);
        Assert.Equal(1, repaired.Delivered);
        Assert.Empty(await store.ListAsync(0, default));
    }

    [Fact]
    public async Task Retention_is_batched_and_preserves_pending_dead_recent_and_audit_events()
    {
        await using var t = await TestDb.CreateAsync();
        await t.Db.WriteAsync(async (c, tx) =>
        {
            for (var i = 1; i <= 5; i++)
            {
                await EventStore.AppendAsync(c, tx, EventEnvelope.Create(i == 2 ? "WorkflowChanged" : "ProviderChanged", new { }));
            }
            await c.ExecuteAsync("""
                UPDATE outbox SET dispatched_at=1 WHERE id IN (1,2,3);
                UPDATE outbox SET last_error='DEAD: failed', attempts=10 WHERE id=3;
                UPDATE outbox SET dispatched_at=100 WHERE id=4;
                """, transaction: tx);
        });

        Assert.Equal(1, await OutboxMaintenance.CleanAsync(t.Db, 50, 1, default));
        Assert.Equal(1, await OutboxMaintenance.CleanAsync(t.Db, 50, 1, default));
        Assert.Equal(0, await OutboxMaintenance.CleanAsync(t.Db, 50, 1, default));
        await using var reader = await t.Db.OpenReadAsync();
        Assert.Equal(new long[] { 3, 4, 5 }, await reader.QueryAsync<long>("SELECT id FROM outbox ORDER BY id"));
        Assert.Equal(4, await reader.ExecuteScalarAsync<int>("SELECT count(*) FROM events"));
        Assert.Equal(1, await reader.ExecuteScalarAsync<int>("SELECT count(*) FROM events WHERE type='WorkflowChanged'"));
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
