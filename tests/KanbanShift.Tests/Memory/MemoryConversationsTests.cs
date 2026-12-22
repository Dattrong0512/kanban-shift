using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Memory;
using KanbanShift.Modules.Memory.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Terminals.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

public sealed class MemoryConversationsTests
{
    [Fact]
    public async Task Migration_0040_keeps_longest_session_per_project_and_provider_and_cleans_fts()
    {
        await using var t = new TestDb();
        var runner = new MigrationRunner(t.Db);
        await runner.MigrateAsync([.. MigrationRunner.LoadEmbedded().Where(m => m.Version < 40)]);
        await t.Db.WriteAsync((c, tx) => c.ExecuteAsync("""
            INSERT INTO conversations(id, project_id, source, source_key, provider, cli_session_id, started_at, updated_at)
            VALUES ('a','p','terminal','term:a','codex','cli',0,1), ('b','p','terminal','term:b','codex','cli',0,2),
                   ('c','p','terminal','term:c','claudeCode','cli',0,3), ('d','q','terminal','term:d','codex','cli',0,4);
            INSERT INTO conversation_turns VALUES ('1','a',1,'user',0,'hello','hello'), ('2','a',2,'assistant',1,'reply','reply'),
                                                   ('3','b',1,'user',0,'discarded','discarded');
            """, transaction: tx));
        await runner.MigrateAsync();
        await using var db = await t.Db.OpenReadAsync();
        Assert.Equal(["a", "c", "d"], (await db.QueryAsync<string>("SELECT id FROM conversations ORDER BY id")).ToArray());
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_turns_fts WHERE conversation_turns_fts MATCH 'discarded'"));
    }

    [Fact]
    public async Task Search_folds_vietnamese_diacritics_and_highlights_matching_words()
    {
        await using var env = await SessionsTests.SetupAsync();
        var store = env.Ctx.F.App.Services.GetRequiredService<ConversationStore>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var convId = await store.UpsertConversationTurnsAsync(new ConversationUpsertRequest(
            env.ProjectId,
            "workflow",
            "wf:vn-1",
            "claudeCode",
            "cli-vn-1",
            env.Tickets[0],
            "PROJ-1",
            "implement",
            TranscriptPath: null,
            now - 5_000,
            now,
            NewIndexedOffset: 2,
            TranscriptMissing: false,
            ResetExistingTurns: false,
            [
                new ConversationTurnInput(1, "user", now - 4_000, "Please check role access rules."),
                new ConversationTurnInput(2, "assistant", now - 1_000, VietnameseSamples.DirectorSentence),
            ]));

        Assert.NotNull(convId);

        var res = await env.Ctx.JsonAsync(
            HttpMethod.Get,
            $"/api/projects/{env.ProjectId}/conversations?q={Uri.EscapeDataString(VietnameseSamples.DirectorFoldedQuery)}");

        Assert.Equal(1, res.GetProperty("totalConversations").GetInt32());
        Assert.True(res.GetProperty("indexingEnabled").GetBoolean());
        var group = Assert.Single(res.GetProperty("groups").EnumerateArray());
        Assert.Equal("PROJ-1", group.GetProperty("ticketKey").GetString());
        var match = Assert.Single(group.GetProperty("conversations").EnumerateArray());
        var snippet = match.GetProperty("snippet").GetString()!;
        Assert.Contains(VietnameseSamples.DirectorTitle, snippet, StringComparison.Ordinal);

        var highlights = match.GetProperty("highlights").EnumerateArray()
            .Select(h => snippet.Substring(h.GetProperty("start").GetInt32(), h.GetProperty("length").GetInt32()))
            .ToList();
        Assert.Equal(2, highlights.Count);
        Assert.Equal(VietnameseSamples.DirectorTitle, string.Join(' ', highlights));
    }

    [Fact]
    public async Task Secret_redactor_scrubs_tokens_before_sqlite_and_fts_write()
    {
        await using var env = await SessionsTests.SetupAsync();
        var store = env.Ctx.F.App.Services.GetRequiredService<ConversationStore>();
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        const string FakeApiKey = "sk-ant-api03-FakeSecretToken1234567890ABCDEF";
        const string FakeBearer = "fake-bearer-secret-9876543210XYZ";

        await store.UpsertConversationTurnsAsync(new ConversationUpsertRequest(
            env.ProjectId,
            "terminal",
            "term:secret-1",
            "claudeCode",
            "cli-secret-1",
            env.Tickets[0],
            "PROJ-1",
            null,
            TranscriptPath: null,
            now - 1_000,
            now,
            NewIndexedOffset: 128,
            TranscriptMissing: false,
            ResetExistingTurns: false,
            [
                new ConversationTurnInput(1, "user", now - 500, $"Debug auth with {FakeApiKey} and Authorization: Bearer {FakeBearer}."),
            ]));

        await using var c = await db.OpenReadAsync();
        var storedText = await c.ExecuteScalarAsync<string>("SELECT text FROM conversation_turns LIMIT 1");
        var storedFolded = await c.ExecuteScalarAsync<string>("SELECT folded_text FROM conversation_turns LIMIT 1");
        Assert.NotNull(storedText);
        Assert.Contains(SecretRedactor.Mask, storedText, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeApiKey, storedText, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeBearer, storedText, StringComparison.Ordinal);
        Assert.DoesNotContain("FakeSecretToken", storedFolded!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("9876543210xyz", storedFolded!, StringComparison.OrdinalIgnoreCase);

        var ftsHitsApiKey = await c.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM conversation_turns_fts WHERE conversation_turns_fts MATCH '\"FakeSecretToken1234567890ABCDEF\"'");
        var ftsHitsBearer = await c.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM conversation_turns_fts WHERE conversation_turns_fts MATCH '\"9876543210xyz\"'");
        Assert.Equal(0, ftsHitsApiKey);
        Assert.Equal(0, ftsHitsBearer);
    }

    [Fact]
    public async Task Toggle_off_stops_indexing_and_clear_empties_tables_and_fts()
    {
        await using var env = await SessionsTests.SetupAsync();
        var store = env.Ctx.F.App.Services.GetRequiredService<ConversationStore>();
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var initialStatus = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/memory/conversation-indexing");
        Assert.True(initialStatus.GetProperty("enabled").GetBoolean());

        var firstId = await store.UpsertConversationTurnsAsync(new ConversationUpsertRequest(
            env.ProjectId,
            "workflow",
            "wf:toggle-1",
            "codex",
            "cli-t1",
            env.Tickets[0],
            "PROJ-1",
            "plan",
            null,
            now - 1_000,
            now,
            1,
            false,
            false,
            [new ConversationTurnInput(1, "assistant", now, "Initial indexed architecture note.")]));
        Assert.NotNull(firstId);

        var disabled = await env.Ctx.JsonAsync(
            HttpMethod.Put,
            $"/api/projects/{env.ProjectId}/memory/conversation-indexing",
            new { enabled = false });
        Assert.False(disabled.GetProperty("enabled").GetBoolean());
        Assert.Equal(1, disabled.GetProperty("conversationCount").GetInt32());

        var blockedId = await store.UpsertConversationTurnsAsync(new ConversationUpsertRequest(
            env.ProjectId,
            "workflow",
            "wf:toggle-2",
            "codex",
            "cli-t2",
            env.Tickets[0],
            "PROJ-1",
            "implement",
            null,
            now,
            now + 500,
            1,
            false,
            false,
            [new ConversationTurnInput(1, "assistant", now + 500, "Should never be indexed while paused.")]));
        Assert.Null(blockedId);

        var afterOff = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/conversations?q=paused");
        Assert.Equal(0, afterOff.GetProperty("totalConversations").GetInt32());
        Assert.False(afterOff.GetProperty("indexingEnabled").GetBoolean());

        await env.Ctx.JsonAsync(HttpMethod.Delete, $"/api/projects/{env.ProjectId}/conversations", null, HttpStatusCode.NoContent);

        await using var c = await db.OpenReadAsync();
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM conversations WHERE project_id = @p", new { p = env.ProjectId }));
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM conversation_turns"));
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM conversation_turns_fts WHERE conversation_turns_fts MATCH '\"architecture\"'"));
    }

    [Fact]
    public async Task Removing_project_clears_conversation_index_via_project_removal_hook()
    {
        await using var env = await SessionsTests.SetupAsync();
        var store = env.Ctx.F.App.Services.GetRequiredService<ConversationStore>();
        var projects = env.Ctx.F.App.Services.GetRequiredService<IProjectsFacade>();
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await store.UpsertConversationTurnsAsync(new ConversationUpsertRequest(
            env.ProjectId,
            "workflow",
            "wf:remove-1",
            "claudeCode",
            null,
            env.Tickets[0],
            "PROJ-1",
            "explain",
            null,
            now - 1_000,
            now,
            1,
            false,
            false,
            [new ConversationTurnInput(1, "assistant", now, "Unique token alpha_project_cleanup_check.")]));

        Assert.True(await projects.RemoveAsync(env.ProjectId));

        await using var c = await db.OpenReadAsync();
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM conversations WHERE project_id = @p", new { p = env.ProjectId }));
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM conversation_turns"));
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM conversation_turns_fts WHERE conversation_turns_fts MATCH '\"alpha_project_cleanup_check\"'"));
    }

    [Fact]
    public async Task Transcript_indexer_parses_claude_and_codex_incrementally_excludes_tool_stdout_and_marks_missing()
    {
        await using var env = await SessionsTests.SetupAsync();
        using var logDir = new TempDir();
        var reader = env.Ctx.F.App.Services.GetRequiredService<ISessionLogReader>();
        var store = env.Ctx.F.App.Services.GetRequiredService<ConversationStore>();
        var indexerOptions = env.Ctx.F.App.Services.GetRequiredService<ConversationIndexerOptions>();
        var indexer = env.Ctx.F.App.Services.GetRequiredService<ConversationIndexer>();
        indexerOptions.ClaudeProjectsRoot = logDir.Path;

        var workspacePath = env.Repo.Path;
        var slug = SessionLogLocator.ClaudeWorkspaceSlug(workspacePath);
        var claudeSlugDir = Directory.CreateDirectory(Path.Combine(logDir.Path, slug));
        var claudeLog = Path.Combine(claudeSlugDir.FullName, "claude-sess-42.jsonl");

        await File.WriteAllTextAsync(claudeLog, string.Join('\n',
        [
            JsonSerializer.Serialize(new
            {
                type = "user",
                sessionId = "claude-sess-42",
                cwd = workspacePath,
                timestamp = "2026-12-18T10:00:00Z",
                message = new { content = "Investigate payment timeout." },
            }),
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                timestamp = "2026-12-18T10:00:05Z",
                message = new
                {
                    content = new object[]
                    {
                        new { type = "text", text = "Checking the payment retry configuration." },
                        new { type = "tool_use", id = "tu-1", name = "Bash", input = new { command = "dotnet test --filter Payment" } },
                    },
                },
            }),
            JsonSerializer.Serialize(new
            {
                type = "user",
                timestamp = "2026-12-18T10:00:06Z",
                message = new
                {
                    content = new object[]
                    {
                        new { type = "tool_result", tool_use_id = "tu-1", content = "RAW_STDOUT_SHOULD_NEVER_BE_INDEXED_9999" },
                    },
                },
            }),
        ]) + "\n");

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var terminal = new TerminalDescriptor(
            "term-42",
            env.ProjectId,
            env.Tickets[0],
            "PROJ-1",
            ProviderKind.ClaudeCode,
            null,
            "claude-sonnet-4-6",
            null,
            TerminalRole.Code,
            false,
            TerminalPermissionMode.AcceptEdits,
            "claude-sess-42",
            null,
            workspacePath,
            null,
            TerminalStatus.Exited,
            null,
            null,
            false,
            0,
            null,
            120,
            32,
            now - 10_000,
            now - 9_000,
            now);

        Assert.True(await indexer.IndexTerminalAsync(terminal));

        var firstSearch = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/conversations?q=payment");
        var convId = firstSearch.GetProperty("groups")[0].GetProperty("conversations")[0].GetProperty("conversationId").GetString()!;

        // Append a second turn and ensure incremental indexing advances offset without duplicating earlier turns.
        await File.AppendAllTextAsync(claudeLog, JsonSerializer.Serialize(new
        {
            type = "assistant",
            timestamp = "2026-12-18T10:01:00Z",
            message = new { content = new object[] { new { type = "text", text = "Fixed retry backoff to exponential." } } },
        }) + "\n");

        var resumed = terminal with { TerminalId = "term-43" };
        Assert.True(await indexer.IndexTerminalAsync(resumed));
        Assert.False(await indexer.IndexTerminalAsync(terminal with { TerminalId = "term-44" }));
        Assert.False(await indexer.IndexTerminalAsync(terminal));

        var detailBeforeDelete = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/conversations/{convId}");
        Assert.False(detailBeforeDelete.GetProperty("transcriptMissing").GetBoolean());
        Assert.True(detailBeforeDelete.GetProperty("canResume").GetBoolean());
        var turns = detailBeforeDelete.GetProperty("turns").EnumerateArray().ToList();
        Assert.Equal(4, turns.Count);
        Assert.Equal(["user", "assistant", "tool", "assistant"], turns.Select(t => t.GetProperty("role").GetString()).ToArray());
        Assert.DoesNotContain(turns, t => t.GetProperty("text").GetString()!.Contains("RAW_STDOUT_SHOULD_NEVER_BE_INDEXED_9999", StringComparison.Ordinal));
        Assert.Contains("Running: dotnet test --filter Payment", turns[2].GetProperty("text").GetString(), StringComparison.Ordinal);

        // Delete original transcript file: conversation remains readable with transcriptMissing = true.
        File.Delete(claudeLog);
        var detailAfterDelete = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/conversations/{convId}");
        Assert.True(detailAfterDelete.GetProperty("transcriptMissing").GetBoolean());
        Assert.False(detailAfterDelete.GetProperty("canResume").GetBoolean());
        Assert.Equal(4, detailAfterDelete.GetProperty("turns").GetArrayLength());

        // Also verify Codex rollout parser excludes function_call_output raw stdout.
        var codexFile = Path.Combine(logDir.Path, "rollout-codex-1.jsonl");
        await File.WriteAllTextAsync(codexFile, string.Join('\n',
        [
            JsonSerializer.Serialize(new { type = "session_meta", timestamp = "2026-12-18T10:05:00Z", payload = new { id = "cx-1", cwd = workspacePath } }),
            JsonSerializer.Serialize(new { type = "response_item", timestamp = "2026-12-18T10:05:01Z", payload = new { type = "message", role = "user", content = new[] { new { type = "input_text", text = "Summarize migration 0039" } } } }),
            JsonSerializer.Serialize(new { type = "response_item", timestamp = "2026-12-18T10:05:02Z", payload = new { type = "function_call", name = "exec_command", arguments = "{\"cmd\":\"git status\"}" } }),
            JsonSerializer.Serialize(new { type = "response_item", timestamp = "2026-12-18T10:05:03Z", payload = new { type = "function_call_output", output = "CODEX_RAW_STDOUT_NEVER_INDEXED" } }),
            JsonSerializer.Serialize(new { type = "response_item", timestamp = "2026-12-18T10:05:04Z", payload = new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = "Migration 0039 creates FTS5 tables." } } } }),
        ]) + "\n");

        var codexBatch = await reader.ReadConversationTurnsAsync(ProviderKind.Codex, codexFile, 0);
        Assert.Equal("cx-1", codexBatch.CliSessionId);
        Assert.Equal(3, codexBatch.Turns.Count);
        Assert.Equal(["user", "tool", "assistant"], codexBatch.Turns.Select(t => t.Role).ToArray());
        Assert.DoesNotContain(codexBatch.Turns, t => t.Text.Contains("CODEX_RAW_STDOUT_NEVER_INDEXED", StringComparison.Ordinal));
        _ = store;
    }

    [Fact]
    public async Task Knowledge_pagination_removes_100_row_cap_and_tracks_ticket_metadata_and_recalls()
    {
        await using var env = await SessionsTests.SetupAsync();
        var memory = env.Ctx.F.App.Services.GetRequiredService<MemoryStore>();
        var now = DateTimeOffset.UtcNow;

        // Propose one learning linked to env.TicketId with step = "implement" and 2 files.
        var evt = EventEnvelope.Create(MemoryEvents.Proposed, new
        {
            runId = "run-meta-1",
            version = 1,
            revision = 1,
            step = "implement",
            items = new[] { new Learning("decision", "pscDetails.kind decides individual vs corporate officers", "verified in unit tests", ["a.cs", "b.cs"]) },
        }, env.ProjectId, env.Tickets[0], at: now);
        await memory.HandleAsync(evt, CancellationToken.None);

        // Add 115 additional manual entries to prove there is no hardcoded 100-row cap.
        for (var i = 0; i < 115; i++)
        {
            Assert.True(await memory.ChangeAsync(env.ProjectId, new MemoryChange("add", null, 0, $"Reusable rule number {i:D3}", null), CancellationToken.None));
        }

        var page1 = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/memory?limit=50&offset=0");
        Assert.Equal(116, page1.GetProperty("totalCount").GetInt32());
        Assert.Equal(0, page1.GetProperty("pendingCount").GetInt32());
        Assert.Equal(116, page1.GetProperty("verifiedCount").GetInt32());
        Assert.Equal(50, page1.GetProperty("items").GetArrayLength());

        var page3 = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/memory?limit=50&offset=100");
        Assert.Equal(116, page3.GetProperty("totalCount").GetInt32());
        Assert.Equal(16, page3.GetProperty("items").GetArrayLength());

        // Ticket-linked learning is immediately active (no pending Verify queue); recall it twice with ticketId to assert recall tracking.
        var searchRes = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/memory?q=pscDetails");
        var linked = Assert.Single(searchRes.GetProperty("items").EnumerateArray());
        var linkedId = linked.GetProperty("id").GetString()!;
        Assert.Equal("PROJ-1", linked.GetProperty("ticketKey").GetString());
        Assert.Equal("implement", linked.GetProperty("workflowStep").GetString());
        Assert.Equal(2, linked.GetProperty("fileCount").GetInt32());

        Assert.True(await memory.ChangeAsync(env.ProjectId, new MemoryChange("verify", linkedId, 1, null, null), CancellationToken.None));
        Assert.Single(await memory.RecallAsync(env.ProjectId, "pscDetails", env.Tickets[0]));
        Assert.Single(await memory.RecallAsync(env.ProjectId, "pscDetails", env.Tickets[0]));

        var afterRecall = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/memory?q=pscDetails");
        var enriched = Assert.Single(afterRecall.GetProperty("items").EnumerateArray());
        Assert.Equal(2, enriched.GetProperty("recallCount").GetInt32());
        Assert.Equal("PROJ-1", enriched.GetProperty("lastRecalledTicketKey").GetString());
    }

    [Fact]
    public async Task Search_across_10000_turns_completes_well_under_200ms()
    {
        await using var env = await SessionsTests.SetupAsync();
        var store = env.Ctx.F.App.Services.GetRequiredService<ConversationStore>();
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Bulk-insert 10,000 turns across 100 conversations inside one SQLite write transaction.
        await db.WriteAsync(async (c, tx) =>
        {
            for (var convIdx = 0; convIdx < 100; convIdx++)
            {
                var convId = $"conv-perf-{convIdx:D3}";
                await c.ExecuteAsync(
                    """
                    INSERT INTO conversations(
                        id, project_id, source, source_key, provider, cli_session_id, ticket_id, ticket_key,
                        workflow_step, started_at, updated_at, indexed_offset, transcript_missing)
                    VALUES (@id, @projectId, 'workflow', @sourceKey, 'claudeCode', NULL, @ticketId, 'PROJ-1',
                            'implement', @startedAt, @updatedAt, 100, 0)
                    """,
                    new
                    {
                        id = convId,
                        projectId = env.ProjectId,
                        sourceKey = "wf:" + convId,
                        ticketId = env.Tickets[0],
                        startedAt = now - (convIdx * 1000),
                        updatedAt = now - (convIdx * 500),
                    },
                    tx).ConfigureAwait(false);

                for (var turnIdx = 1; turnIdx <= 100; turnIdx++)
                {
                    var isNeedle = convIdx == 42 && turnIdx == 77;
                    var text = isNeedle
                        ? $"Needle turn discussing {VietnameseSamples.DirectorSentence} and idempotency token."
                        : $"Routine discussion step {convIdx}-{turnIdx} about controller validation and database indexing.";
                    await c.ExecuteAsync(
                        """
                        INSERT INTO conversation_turns(id, conversation_id, seq, role, at, text, folded_text)
                        VALUES (@id, @convId, @seq, 'assistant', @at, @text, @folded)
                        """,
                        new
                        {
                            id = $"turn-{convIdx:D3}-{turnIdx:D3}",
                            convId,
                            seq = turnIdx,
                            at = now - turnIdx,
                            text,
                            folded = KanbanShift.Infrastructure.Text.VietFold.Fold(text),
                        },
                        tx).ConfigureAwait(false);
                }
            }
        });

        // Warm up SQLite page cache once, then measure search latency.
        _ = await store.SearchAsync(env.ProjectId, new ConversationSearchQuery("validation"));

        var sw = Stopwatch.StartNew();
        var result = await store.SearchAsync(env.ProjectId, new ConversationSearchQuery(VietnameseSamples.DirectorFoldedQuery));
        sw.Stop();

        Assert.Equal(1, result.TotalConversations);
        var match = Assert.Single(Assert.Single(result.Groups).Conversations);
        Assert.Equal("conv-perf-042", match.ConversationId);
        Assert.Equal(77, match.MatchedTurnSeq);
        Assert.True(sw.ElapsedMilliseconds < 200, $"Expected 10,000-turn search < 200 ms, took {sw.ElapsedMilliseconds} ms.");
    }
}
