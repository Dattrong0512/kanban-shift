using System.Net;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Memory;
using KanbanShift.Modules.Memory.Contracts;
using KanbanShift.Modules.Providers.Contracts;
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
        Assert.Equal("candidate", entry.State);
        Assert.Contains("[REDACTED]", entry.Sources, StringComparison.Ordinal);
        Assert.DoesNotContain("placeholder", entry.Sources, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Memory_candidates_preserve_provenance_and_require_verification_before_recall()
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
        var candidate = Assert.Single(await memory.ListAsync("p1", VietnameseSamples.SignInFolded, false, CancellationToken.None));
        Assert.Contains("login test", candidate.Sources, StringComparison.Ordinal);
        Assert.Empty(await memory.RecallAsync("p1", VietnameseSamples.SignInLower));
        Assert.True(await memory.ChangeAsync("p1", new MemoryChange("verify", candidate.Id, 1, null, null), CancellationToken.None));
        Assert.Equal(VietnameseSamples.SignInWithEmail, Assert.Single(await memory.RecallAsync("p1", VietnameseSamples.SignInFoldedUpper)));
        Assert.Empty(await memory.RecallAsync("p2", VietnameseSamples.SignInFolded));
        Assert.False(await memory.ChangeAsync("p1", new MemoryChange("archive", candidate.Id, 1, null, null), CancellationToken.None));
        Assert.True(await memory.ChangeAsync("p1", new MemoryChange("edit", candidate.Id, 2, VietnameseSamples.SyncToken, null), CancellationToken.None));
        Assert.Empty(await memory.RecallAsync("p1", VietnameseSamples.SyncFolded));
        Assert.Empty(await memory.ListAsync("p1", VietnameseSamples.SignInFolded, false, CancellationToken.None));
        Assert.Single(await memory.ListAsync("p1", VietnameseSamples.SyncUpper, false, CancellationToken.None));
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
        Assert.Equal(2, page.GetProperty("pendingCount").GetInt32());
        var id = items[0].GetProperty("id").GetString();
        var targetId = items[1].GetProperty("id").GetString();
        await env.Ctx.JsonAsync(HttpMethod.Post, path, new { action = "merge", id, revision = 1, targetId = "other" }, HttpStatusCode.Conflict);
        await env.Ctx.JsonAsync(HttpMethod.Post, path, new { action = "merge", id, revision = 1, targetId, targetRevision = 2 }, HttpStatusCode.Conflict);
        await env.Ctx.JsonAsync(HttpMethod.Post, path, new { action = "merge", id, revision = 1, targetId, targetRevision = 1 }, HttpStatusCode.NoContent);
        var list = (await env.Ctx.JsonAsync(HttpMethod.Get, path)).GetProperty("items");
        Assert.Equal(targetId, Assert.Single(list.EnumerateArray()).GetProperty("id").GetString());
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
