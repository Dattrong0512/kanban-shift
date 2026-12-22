using System.Net;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Memory;
using KanbanShift.Modules.Memory.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Terminals.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

public sealed class MemoryTest
{
    [Fact]
    public async Task Successful_explain_records_a_redacted_learning_from_the_real_workflow()
    {
        await using var env = await SessionsTests.SetupAsync();
        WorkflowTests.Script(env.Claude,
            new
            {
                match = "Current step: Explain.",
                structured = new
                {
                    summary = "Explain",
                    acceptanceCriteria = new[] { "Sign in" },
                    questions = Array.Empty<string>(),
                    learnings = new[] { new Learning("test", "Use the browser harness", "password=placeholder", ["a.txt"]) },
                },
            });
        await WorkflowTests.StartAsync(env);
        await WorkflowTests.WaitAsync(env, "explain/idle");
        var store = env.Ctx.F.App.Services.GetRequiredService<MemoryStore>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        List<MemoryItem> entries;
        while ((entries = await store.ListAsync(env.ProjectId, "harness", false, timeout.Token)).Count == 0)
        {
            await Task.Delay(100, timeout.Token);
        }

        var entry = Assert.Single(entries);
        Assert.Equal("verified", entry.State);
        Assert.Contains("[REDACTED]", entry.Sources, StringComparison.Ordinal);
        Assert.DoesNotContain("placeholder", entry.Sources, StringComparison.Ordinal);

        var recalled = await store.RecallAsync(env.ProjectId, "harness", timeout.Token);
        Assert.Equal("Use the browser harness", Assert.Single(recalled));
    }

    [Fact]
    public async Task Memory_proposals_save_directly_as_verified_preserve_provenance_and_stay_active_on_edit()
    {
        await using var host = await HostFixture.StartAsync();
        var memory = host.App.Services.GetRequiredService<MemoryStore>();
        var payload = new
        {
            runId = "r1",
            version = 2,
            revision = 4,
            items = new[] { new Learning("guide", VietnameseSamples.SignInWithEmail, "login test", ["login.txt"]) },
        };
        var evt = EventEnvelope.Create(MemoryEvents.Proposed, payload, "p1", "t1");
        await memory.HandleAsync(evt, CancellationToken.None);
        await memory.HandleAsync(evt, CancellationToken.None);

        var entry = Assert.Single(await memory.ListAsync("p1", VietnameseSamples.SignInFolded, false, CancellationToken.None));
        Assert.Equal("verified", entry.State);
        Assert.Contains("login test", entry.Sources, StringComparison.Ordinal);
        Assert.Equal(VietnameseSamples.SignInWithEmail, Assert.Single(await memory.RecallAsync("p1", VietnameseSamples.SignInLower)));
        Assert.Equal(VietnameseSamples.SignInWithEmail, Assert.Single(await memory.RecallAsync("p1", VietnameseSamples.SignInFoldedUpper)));
        Assert.Empty(await memory.RecallAsync("p2", VietnameseSamples.SignInFolded));

        Assert.True(await memory.ChangeAsync("p1", new MemoryChange("edit", entry.Id, 1, VietnameseSamples.SyncToken, null), CancellationToken.None));
        Assert.False(await memory.ChangeAsync("p1", new MemoryChange("archive", entry.Id, 1, null, null), CancellationToken.None));
        Assert.Equal(VietnameseSamples.SyncToken, Assert.Single(await memory.RecallAsync("p1", VietnameseSamples.SyncFolded)));
        Assert.Empty(await memory.ListAsync("p1", VietnameseSamples.SignInFolded, false, CancellationToken.None));

        var edited = Assert.Single(await memory.ListAsync("p1", VietnameseSamples.SyncUpper, false, CancellationToken.None));
        Assert.Equal("verified", edited.State);
    }

    [Fact]
    public async Task TurnCompleted_chat_and_workflow_replies_auto_save_as_verified_memory()
    {
        await using var env = await SessionsTests.SetupAsync();
        var memory = env.Ctx.F.App.Services.GetRequiredService<MemoryStore>();
        Assert.True(memory.CanHandle(SessionEventTypes.TurnCompleted));
        Assert.True(memory.CanHandle(MemoryEvents.Proposed));

        var chatEvent = EventEnvelope.Create(SessionEventTypes.TurnCompleted, new
        {
            sessionId = "sess-chat-1",
            status = "completed",
            isError = false,
            outcomeStatus = "ok",
            assistantText = "  Always validate webhook signatures\n\nwith password=supersecretvalue before parsing JSON payloads.  ",
        }, env.ProjectId, env.Tickets[0], "sess-chat-1");
        await memory.HandleAsync(chatEvent, CancellationToken.None);

        // Identical reply (with different casing & whitespace) deduplicates cleanly by body_hash.
        var duplicateChatEvent = EventEnvelope.Create(SessionEventTypes.TurnCompleted, new
        {
            sessionId = "sess-chat-2",
            status = "completed",
            isError = false,
            outcomeStatus = "ok",
            assistantText = "always validate webhook signatures with password=supersecretvalue before parsing json payloads.",
        }, env.ProjectId, env.Tickets[0], "sess-chat-2");
        await memory.HandleAsync(duplicateChatEvent, CancellationToken.None);

        var chatItems = await memory.ListAsync(env.ProjectId, "webhook signatures", false, CancellationToken.None);
        var chatItem = Assert.Single(chatItems);
        Assert.Equal("verified", chatItem.State);
        Assert.Equal("reply", chatItem.Kind);
        Assert.Contains("[REDACTED]", chatItem.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("supersecretvalue", chatItem.Body, StringComparison.Ordinal);
        Assert.Contains($"turn:sess-chat-1:{chatEvent.Id}", chatItem.Sources, StringComparison.Ordinal);
        Assert.Null(chatItem.WorkflowStep);
        Assert.Single(await memory.RecallAsync(env.ProjectId, "webhook signatures", env.Tickets[0]));

        // Workflow step reply saves with kind = "step" and workflow_step metadata.
        var stepEvent = EventEnvelope.Create(SessionEventTypes.TurnCompleted, new
        {
            sessionId = "sess-step-1",
            status = "completed",
            isError = false,
            outcomeStatus = "ok",
            workflowStep = "implement",
            assistantText = "Migrated billing invoice queries to use the composite index on project_id and updated_at.",
        }, env.ProjectId, env.Tickets[0], "sess-step-1");
        await memory.HandleAsync(stepEvent, CancellationToken.None);

        var stepItem = Assert.Single(await memory.ListAsync(env.ProjectId, "composite index", false, CancellationToken.None));
        Assert.Equal("verified", stepItem.State);
        Assert.Equal("step", stepItem.Kind);
        Assert.Equal("implement", stepItem.WorkflowStep);
        Assert.Equal("PROJ-1", stepItem.TicketKey);
        Assert.Contains($"turn:sess-step-1:{stepEvent.Id}", stepItem.Sources, StringComparison.Ordinal);

        // Long replies are cleanly truncated to <= 600 characters on a sentence/word boundary.
        var longText = string.Join(" ", Enumerable.Range(1, 20).Select(i => $"Sentence number {i:D2} documents cache invalidation behavior for tenant isolation."));
        var longEvent = EventEnvelope.Create(SessionEventTypes.TurnCompleted, new
        {
            sessionId = "sess-long-1",
            status = "completed",
            isError = false,
            outcomeStatus = "ok",
            assistantText = longText,
        }, env.ProjectId, env.Tickets[0], "sess-long-1");
        await memory.HandleAsync(longEvent, CancellationToken.None);

        var longItem = Assert.Single(await memory.ListAsync(env.ProjectId, "cache invalidation", false, CancellationToken.None));
        Assert.InRange(longItem.Body.Length, 20, 600);
        Assert.EndsWith(".", longItem.Body, StringComparison.Ordinal);

        var page = await memory.ListPageAsync(env.ProjectId, new MemoryListQuery(), CancellationToken.None);
        Assert.Equal(0, page.PendingCount);
        Assert.Equal(3, page.VerifiedCount);
    }

    [Fact]
    public async Task TurnCompleted_skips_errors_trivial_replies_and_raw_json_while_extracting_json_summaries()
    {
        await using var host = await HostFixture.StartAsync();
        var memory = host.App.Services.GetRequiredService<MemoryStore>();

        // 1. Error turn is ignored.
        await memory.HandleAsync(EventEnvelope.Create(SessionEventTypes.TurnCompleted, new
        {
            sessionId = "s-err",
            status = "failed",
            isError = true,
            outcomeStatus = "error",
            assistantText = "This error response should never be stored in project memory.",
        }, "p-filter", "t-1", "s-err"), CancellationToken.None);

        // 2. Interrupted turn is ignored.
        await memory.HandleAsync(EventEnvelope.Create(SessionEventTypes.TurnCompleted, new
        {
            sessionId = "s-int",
            status = "interrupted",
            isError = false,
            outcomeStatus = "interrupted",
            assistantText = "This interrupted response should never be stored in project memory.",
        }, "p-filter", "t-1", "s-int"), CancellationToken.None);

        // 3. Trivial short reply (< 20 chars) is ignored.
        await memory.HandleAsync(EventEnvelope.Create(SessionEventTypes.TurnCompleted, new
        {
            sessionId = "s-short",
            status = "completed",
            isError = false,
            outcomeStatus = "ok",
            assistantText = "Done, looks good!",
        }, "p-filter", "t-1", "s-short"), CancellationToken.None);

        // 4. Pure raw JSON verdict blob without summary/explanation/rationale is ignored.
        await memory.HandleAsync(EventEnvelope.Create(SessionEventTypes.TurnCompleted, new
        {
            sessionId = "s-rawjson",
            status = "completed",
            isError = false,
            outcomeStatus = "ok",
            workflowStep = "codeReview",
            assistantText = """{"verdict":"approved","score":100,"files":["a.cs","b.cs"]}""",
        }, "p-filter", "t-1", "s-rawjson"), CancellationToken.None);

        // 5. Raw JSON verdict WITH a readable summary extracts only the summary text.
        await memory.HandleAsync(EventEnvelope.Create(SessionEventTypes.TurnCompleted, new
        {
            sessionId = "s-jsonsummary",
            status = "completed",
            isError = false,
            outcomeStatus = "ok",
            workflowStep = "codeReview",
            assistantText = """{"verdict":"approved","summary":"Verified all SQLite foreign keys cascade or delete cleanly in MemoryStore."}""",
        }, "p-filter", "t-1", "s-jsonsummary"), CancellationToken.None);

        // 6. Fenced JSON verdict WITH rationale extracts only the rationale text.
        await memory.HandleAsync(EventEnvelope.Create(SessionEventTypes.TurnCompleted, new
        {
            sessionId = "s-fencedjson",
            status = "completed",
            isError = false,
            outcomeStatus = "ok",
            workflowStep = "planReview",
            assistantText = "```json\n{\"verdict\":\"approved\",\"rationale\":\"Plan covers migration 0044 trigger revision bump and full delete cleanup.\"}\n```",
        }, "p-filter", "t-1", "s-fencedjson"), CancellationToken.None);

        var items = await memory.ListAsync("p-filter", null, false, CancellationToken.None);
        Assert.Equal(2, items.Count);
        Assert.All(items, item =>
        {
            Assert.Equal("verified", item.State);
            Assert.Equal("step", item.Kind);
            Assert.DoesNotContain("{", item.Body, StringComparison.Ordinal);
        });
        Assert.Contains(items, item => item.Body == "Verified all SQLite foreign keys cascade or delete cleanly in MemoryStore.");
        Assert.Contains(items, item => item.Body == "Plan covers migration 0044 trigger revision bump and full delete cleanup.");
    }

    [Fact]
    public async Task Real_chat_turn_auto_saves_redacted_assistant_reply_to_active_memory()
    {
        await using var env = await SessionsTests.SetupAsync();
        WorkflowTests.Script(env.Claude,
            new
            {
                match = "Explain caching",
                text = "Cache keys must include tenantId and locale; never log password=chatsecretvalue in diagnostics.",
            });

        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", new
        {
            provider = "claudeCode",
            mode = "ask",
            text = "Explain caching",
        });
        var sessionId = started.GetProperty("id").GetString()!;
        var store = env.Ctx.F.App.Services.GetRequiredService<MemoryStore>();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        List<MemoryItem> entries;
        while ((entries = await store.ListAsync(env.ProjectId, "tenantId", false, timeout.Token)).Count == 0)
        {
            await Task.Delay(100, timeout.Token);
        }

        var item = Assert.Single(entries);
        Assert.Equal("verified", item.State);
        Assert.Equal("reply", item.Kind);
        Assert.Contains("[REDACTED]", item.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("chatsecretvalue", item.Body, StringComparison.Ordinal);
        Assert.Contains($"turn:{sessionId}:", item.Sources, StringComparison.Ordinal);
        Assert.Single(await store.RecallAsync(env.ProjectId, "tenantId", env.Tickets[0], timeout.Token));
    }

    [Fact]
    public async Task ChangeAsync_add_saves_verified_and_delete_permanently_removes_all_related_rows()
    {
        await using var env = await SessionsTests.SetupAsync();
        var path = $"/api/projects/{env.ProjectId}/memory";
        var memory = env.Ctx.F.App.Services.GetRequiredService<MemoryStore>();
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();

        await env.Ctx.JsonAsync(HttpMethod.Post, path, new
        {
            action = "add",
            body = "Use immutable plan versions after Plan Review approves a ticket.",
            ticketId = env.Tickets[0],
            workflowStep = "planReview",
            evidence = "D16 decision",
        }, HttpStatusCode.NoContent);

        var page = await env.Ctx.JsonAsync(HttpMethod.Get, path);
        Assert.Equal(1, page.GetProperty("totalCount").GetInt32());
        Assert.Equal(0, page.GetProperty("pendingCount").GetInt32());
        Assert.Equal(1, page.GetProperty("verifiedCount").GetInt32());
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        var id = item.GetProperty("id").GetString()!;
        Assert.Equal("verified", item.GetProperty("state").GetString());

        // Populate memory_recalls and memory_vectors to verify delete cleans every dependent table cleanly.
        Assert.Single(await memory.RecallAsync(env.ProjectId, "immutable plan versions", env.Tickets[0]));
        await db.WriteAsync((c, tx) => c.ExecuteAsync("""
            INSERT INTO memory_vectors(memory_id, body_hash, model, dimensions, embedding)
            SELECT id, body_hash, 'test-model', 2, X'0000803F00000000'
            FROM memories
            WHERE id = @id
            """, new
        {
            id,
        }, tx));

        // Cross-project and stale-revision deletes are refused.
        Assert.False(await memory.ChangeAsync("other-project", new MemoryChange("delete", id, 1, null, null), CancellationToken.None));
        await env.Ctx.JsonAsync(HttpMethod.Post, path, new
        {
            action = "delete",
            id,
            revision = 99,
        }, HttpStatusCode.Conflict);

        // Permanent delete via HTTP endpoint removes all rows across memories, FTS5, sources, recalls, versions, vectors.
        await env.Ctx.JsonAsync(HttpMethod.Post, path, new
        {
            action = "delete",
            id,
            revision = 1,
        }, HttpStatusCode.NoContent);

        // Second delete returns 409 (not found).
        await env.Ctx.JsonAsync(HttpMethod.Post, path, new
        {
            action = "delete",
            id,
            revision = 1,
        }, HttpStatusCode.Conflict);

        var afterPage = await memory.ListPageAsync(env.ProjectId, new MemoryListQuery(), CancellationToken.None);
        Assert.Empty(afterPage.Items);
        Assert.Equal(0, afterPage.TotalCount);
        Assert.Equal(0, afterPage.VerifiedCount);
        Assert.Empty(await memory.RecallAsync(env.ProjectId, "immutable plan versions"));

        await using (var c = await db.OpenReadAsync())
        {
            Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM memories WHERE id = @id", new { id }));
            Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM memory_sources WHERE memory_id = @id", new { id }));
            Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM memory_recalls WHERE memory_id = @id", new { id }));
            Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM memory_versions WHERE memory_id = @id", new { id }));
            Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM memory_vectors WHERE memory_id = @id", new { id }));
            Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM memory_fts WHERE memory_fts MATCH '\"immutable\"'"));
        }

        // Re-adding the exact same text after permanent delete succeeds cleanly.
        await env.Ctx.JsonAsync(HttpMethod.Post, path, new
        {
            action = "add",
            body = "Use immutable plan versions after Plan Review approves a ticket.",
        }, HttpStatusCode.NoContent);
        Assert.Single(await memory.RecallAsync(env.ProjectId, "immutable plan versions"));
    }

    [Fact]
    public async Task Memory_merge_deduplicates_entries_and_refuses_cross_project_changes()
    {
        await using var env = await SessionsTests.SetupAsync();
        var path = $"/api/projects/{env.ProjectId}/memory";
        foreach (var body in new[] { "Use xUnit", "use  xUnit", "Prefer xUnit" })
        {
            await env.Ctx.JsonAsync(HttpMethod.Post, path, new { action = "add", body }, HttpStatusCode.NoContent);
        }

        var page = await env.Ctx.JsonAsync(HttpMethod.Get, path);
        var items = page.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal(2, page.GetProperty("totalCount").GetInt32());
        Assert.Equal(0, page.GetProperty("pendingCount").GetInt32());
        Assert.Equal(2, page.GetProperty("verifiedCount").GetInt32());
        var id = items[0].GetProperty("id").GetString();
        var targetId = items[1].GetProperty("id").GetString();
        await env.Ctx.JsonAsync(HttpMethod.Post, path, new { action = "merge", id, revision = 1, targetId = "other" }, HttpStatusCode.Conflict);
        await env.Ctx.JsonAsync(HttpMethod.Post, path, new { action = "merge", id, revision = 1, targetId, targetRevision = 2 }, HttpStatusCode.Conflict);
        await env.Ctx.JsonAsync(HttpMethod.Post, path, new { action = "merge", id, revision = 1, targetId, targetRevision = 1 }, HttpStatusCode.NoContent);
        var list = (await env.Ctx.JsonAsync(HttpMethod.Get, path)).GetProperty("items");
        Assert.Equal(targetId, Assert.Single(list.EnumerateArray()).GetProperty("id").GetString());

        // Deleting a merge target also cleans up merged tombstone rows without violating foreign keys.
        await env.Ctx.JsonAsync(HttpMethod.Post, path, new { action = "delete", id = targetId, revision = 1 }, HttpStatusCode.NoContent);
        Assert.Empty((await env.Ctx.JsonAsync(HttpMethod.Get, path)).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Migration_0044_promotes_legacy_candidates_on_upgrade_and_runs_cleanly_on_fresh_db()
    {
        // Fresh DB applies migration 0044 cleanly.
        await using (var fresh = new TestDb())
        {
            var freshRunner = new MigrationRunner(fresh.Db);
            await freshRunner.MigrateAsync();
            await using var readFresh = await fresh.Db.OpenReadAsync();
            Assert.Equal(1, await readFresh.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM schema_migrations WHERE version = 44"));
        }

        // Upgraded DB promotes unmerged legacy candidate rows to verified while leaving merged/archived rows untouched.
        await using var upgraded = new TestDb();
        var runner = new MigrationRunner(upgraded.Db);
        await runner.MigrateAsync([.. MigrationRunner.LoadEmbedded().Where(m => m.Version < 44)]);
        await upgraded.Db.WriteAsync((c, tx) => c.ExecuteAsync("""
            INSERT INTO memories(id, project_id, body, body_hash, kind, state, revision, updated_at, merged_into)
            VALUES
                ('m-verified', 'p1', 'Already verified memory', 'H1', 'guide', 'verified', 1, 1000, NULL),
                ('m-candidate', 'p1', 'Legacy candidate memory', 'H2', 'guide', 'candidate', 1, 1001, NULL),
                ('m-merged', 'p1', 'Merged candidate memory', 'H3', 'guide', 'candidate', 1, 1002, 'm-verified'),
                ('m-archived', 'p1', 'Archived memory', 'H4', 'guide', 'archived', 1, 1003, NULL);
            """, transaction: tx));

        await runner.MigrateAsync();

        await using var read = await upgraded.Db.OpenReadAsync();
        var states = (await read.QueryAsync<(string Id, string State, int Revision)>(
            "SELECT id, state, revision FROM memories ORDER BY id")).ToDictionary(r => r.Id);
        Assert.Equal(("verified", 1), (states["m-verified"].State, states["m-verified"].Revision));
        Assert.Equal(("verified", 2), (states["m-candidate"].State, states["m-candidate"].Revision));
        Assert.Equal(("candidate", 1), (states["m-merged"].State, states["m-merged"].Revision));
        Assert.Equal(("archived", 1), (states["m-archived"].State, states["m-archived"].Revision));

        var versionStates = (await read.QueryAsync<(int Revision, string State)>(
            "SELECT revision, state FROM memory_versions WHERE memory_id = 'm-candidate' ORDER BY revision")).ToArray();
        Assert.Equal([(1, "candidate"), (2, "verified")], versionStates);
    }

    [Fact]
    public async Task ConversationIndexer_ignores_workspace_shell_terminals()
    {
        using var claudeRoot = new TempDir();
        using var workspace = new TempDir();
        var cliSessionId = "shell-should-never-index";
        var slugDir = Path.Combine(claudeRoot.Path, KanbanShift.Modules.Sessions.Contracts.SessionLogLocator.ClaudeWorkspaceSlug(workspace.Path));
        Directory.CreateDirectory(slugDir);
        await File.WriteAllTextAsync(
            Path.Combine(slugDir, cliSessionId + ".jsonl"),
            """{"type":"user","timestamp":"2026-12-20T00:00:00Z","message":{"role":"user","content":"should not be indexed"}}""" + "\n",
            TestContext.Current.CancellationToken);

        await using var host = await HostFixture.StartAsync(s =>
        {
            s.AddSingleton(new ConversationIndexerOptions
            {
                ClaudeProjectsRoot = claudeRoot.Path,
            });
        });

        var indexer = host.App.Services.GetRequiredService<ConversationIndexer>();
        var shellDescriptor = new TerminalDescriptor(
            "term-shell-ignore",
            "proj-1",
            "t-1",
            "PROJ-1",
            ProviderKind.ClaudeCode,
            null,
            "pwsh",
            null,
            TerminalRole.Code,
            false,
            TerminalPermissionMode.Default,
            cliSessionId,
            null,
            workspace.Path,
            null,
            TerminalStatus.Exited,
            null,
            null,
            false,
            0,
            null,
            120,
            30,
            1000,
            1000,
            2000)
        {
            Kind = TerminalKind.Shell,
        };

        var indexed = await indexer.IndexTerminalAsync(shellDescriptor, TestContext.Current.CancellationToken);
        Assert.False(indexed);
    }
}
