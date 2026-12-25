using System.Net;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Automation;
using KanbanShift.Modules.Automation.Contracts;
using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

public sealed class AutomationTest
{
    private static Rule Hook(string body) => new("hook", "preflight", body, "BeforeStepStart", "*", "*", 1, 5, true, false, false);

    [Fact]
    public async Task Repository_hook_revokes_trust_when_script_changes()
    {
        await using var env = await SessionsTests.SetupAsync();
        var dir = Directory.CreateDirectory(Path.Combine(env.Repo.Path, ".kanbanshift")).FullName;
        var script = Path.Combine(dir, "check" + RepositoryManifestReader.ScriptExtension);
        await File.WriteAllTextAsync(script, "echo ok");
        await File.WriteAllTextAsync(Path.Combine(dir, "hooks.json"),
            """[{"name":"check","event":"BeforeStepStart","script":true}]""");
        var path = $"/api/projects/{env.ProjectId}/automation";
        var state = await env.Ctx.JsonAsync(HttpMethod.Get, path);
        Assert.Empty(state.GetProperty("rules").EnumerateArray());
        var suggestion = Assert.Single(state.GetProperty("suggestions").EnumerateArray());
        Assert.Equal("echo ok", suggestion.GetProperty("body").GetString());
        await env.Ctx.JsonAsync(HttpMethod.Put, path, suggestion, HttpStatusCode.NoContent);
        await TrustAsync(env, path);
        await File.WriteAllTextAsync(script, "echo changed");
        var service = env.Ctx.F.App.Services.GetRequiredService<IAutomation>();
        await service.FireAsync("BeforeStepStart", new AutomationContext(env.ProjectId, env.Tickets[0], env.Repo.Path, "explain"));
        state = await env.Ctx.JsonAsync(HttpMethod.Get, path);
        Assert.Empty(state.GetProperty("runs").EnumerateArray());
        Assert.False(state.GetProperty("rules")[0].GetProperty("trusted").GetBoolean());
        await env.Ctx.JsonAsync(HttpMethod.Put, path, suggestion, HttpStatusCode.BadRequest);
        await File.WriteAllTextAsync(script, "echo ok");
        state = await env.Ctx.JsonAsync(HttpMethod.Get, path);
        Assert.False(state.GetProperty("rules")[0].GetProperty("enabled").GetBoolean());
    }

    private static async Task TrustAsync(SessionsTests.Env env, string path)
    {
        var state = await env.Ctx.JsonAsync(HttpMethod.Get, path);
        var row = Assert.Single(state.GetProperty("rules").EnumerateArray());
        var version = row.GetProperty("version").GetInt32();
        var url = path + "/" + row.GetProperty("id").GetString();
        await env.Ctx.JsonAsync(HttpMethod.Post, url, new { action = "trust", version, hash = "wrong" }, HttpStatusCode.Conflict);
        await env.Ctx.JsonAsync(HttpMethod.Post, url, new { action = "trust", version, hash = row.GetProperty("hash").GetString() }, HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Automation_requires_trust_rechecks_edits_and_blocks_on_before_failure()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        var path = $"/api/projects/{env.ProjectId}/automation";
        var service = env.Ctx.F.App.Services.GetRequiredService<IAutomation>();
        var context = new AutomationContext(env.ProjectId, env.Tickets[0], env.Repo.Path, "explain");
        await env.Ctx.JsonAsync(HttpMethod.Put, path, Hook("git push origin main"), HttpStatusCode.BadRequest);
        await env.Ctx.JsonAsync(HttpMethod.Put, path, Hook("echo approved"), HttpStatusCode.NoContent);
        Assert.Null(await service.FireAsync("BeforeStepStart", context));
        Assert.Empty((await env.Ctx.JsonAsync(HttpMethod.Get, path)).GetProperty("runs").EnumerateArray());
        await TrustAsync(env, path);
        Assert.Null(await service.FireAsync("BeforeStepStart", context));
        var run = Assert.Single((await env.Ctx.JsonAsync(HttpMethod.Get, path)).GetProperty("runs").EnumerateArray());
        Assert.Equal("passed", run.GetProperty("status").GetString());
        Assert.Contains("approved", run.GetProperty("output").GetString(), StringComparison.Ordinal);
        await env.Ctx.JsonAsync(HttpMethod.Put, path, Hook("git rev-parse --verify nonexistent-ref"), HttpStatusCode.NoContent);
        Assert.Null(await service.FireAsync("BeforeStepStart", context));
        Assert.Single((await env.Ctx.JsonAsync(HttpMethod.Get, path)).GetProperty("runs").EnumerateArray());
        await TrustAsync(env, path);
        await WorkflowTests.StartAsync(env);
        var blocked = await WorkflowTests.WaitAsync(env, "explain/blocked");
        Assert.Equal("hookFailed", blocked.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Automation_limits_skills_and_project_read_tools_by_grant()
    {
        await using var env = await SessionsTests.SetupAsync();
        var path = $"/api/projects/{env.ProjectId}/automation";
        var service = env.Ctx.F.App.Services.GetRequiredService<IAutomation>();
        var skill = Hook("# House Style\n\nFollow the house style rules in every file.") with
        {
            Kind = "skill",
            Step = "plan",
            Provider = "codex",
            Blocking = false,
        };
        await env.Ctx.JsonAsync(HttpMethod.Put, path, skill, HttpStatusCode.NoContent);
        await TrustAsync(env, path);

        var catalog = await service.SkillCatalogAsync(env.ProjectId, "plan", "codex");
        var entry = Assert.Single(catalog);
        Assert.Equal("preflight", entry.Name);
        Assert.Equal(1, entry.Version);
        Assert.Equal("House Style", entry.Description);
        Assert.DoesNotContain("every file", entry.Description, StringComparison.Ordinal);

        Assert.Empty(await service.SkillCatalogAsync(env.ProjectId, "implement", "codex"));
        Assert.Empty(await service.SkillCatalogAsync("other", "plan", "codex"));

        var loaded = await service.GetSkillAsync(env.ProjectId, "preflight", "plan", "codex");
        Assert.NotNull(loaded);
        Assert.Contains("Follow the house style rules in every file.", loaded.Body, StringComparison.Ordinal);
        Assert.Null(await service.GetSkillAsync(env.ProjectId, "preflight", "implement", "codex"));
        Assert.Null(await service.GetSkillAsync("other", "preflight", "plan", "codex"));

        var tool = skill with { Kind = "mcp", Name = "executeWrite", Body = "https://example.invalid/mcp" };
        await env.Ctx.JsonAsync(HttpMethod.Put, path, tool, HttpStatusCode.BadRequest);
        await env.Ctx.JsonAsync(HttpMethod.Put, path, tool with { Name = "getInfo" }, HttpStatusCode.NoContent);
        var rules = (await env.Ctx.JsonAsync(HttpMethod.Get, path)).GetProperty("rules").EnumerateArray();
        var row = rules.Single(x => x.GetProperty("rule").GetProperty("kind").GetString() == "mcp");
        await env.Ctx.JsonAsync(HttpMethod.Post, path + "/" + row.GetProperty("id").GetString(),
            new { action = "trust", version = 1, hash = row.GetProperty("hash").GetString() }, HttpStatusCode.NoContent);
        Assert.Equal(["getInfo"], await service.ReadToolsAsync(env.ProjectId, default));
        Assert.Empty(await service.ReadToolsAsync("other", default));
        Assert.Null(await service.CallAsync("other", "getInfo", new Dictionary<string, object?>(), default));
    }

    [Fact]
    public async Task Skill_catalog_extracts_descriptions_and_workflow_brief_omits_full_body()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        var path = $"/api/projects/{env.ProjectId}/automation";
        var service = env.Ctx.F.App.Services.GetRequiredService<IAutomation>();

        var frontmatterBody = """
            ---
            name: review-checklist
            description: >
              Check every edge case
              and verify error paths.
            ---
            # Detailed Checklist
            SECRET_BODY_MARKER_ALPHA must never be injected into the brief.
            """;
        var headingBody = "\n\n##   First Line Heading   \n\nSECRET_BODY_MARKER_BETA should only come from get_skill.";
        var longFirstLineBody = "# " + new string('A', 220) + "\nSECRET_BODY_MARKER_GAMMA";
        var frontmatterNoDescBody = "---\nname: no-desc\n---\n\n### Fallback Heading After Frontmatter\nSECRET_BODY_MARKER_DELTA";

        var rulesToSave = new[]
        {
            Hook(frontmatterBody) with { Kind = "skill", Name = "frontmatter_skill", Step = "explain", Provider = "*", Order = 1, Blocking = false },
            Hook(headingBody) with { Kind = "skill", Name = "heading_skill", Step = "*", Provider = "claudeCode", Order = 2, Blocking = false },
            Hook(longFirstLineBody) with { Kind = "skill", Name = "long_desc_skill", Step = "explain", Provider = "*", Order = 3, Blocking = false },
            Hook(frontmatterNoDescBody) with { Kind = "skill", Name = "nodesc_skill", Step = "explain", Provider = "*", Order = 4, Blocking = false },
        };

        foreach (var rule in rulesToSave)
        {
            await env.Ctx.JsonAsync(HttpMethod.Put, path, rule, HttpStatusCode.NoContent);
        }

        var state = await env.Ctx.JsonAsync(HttpMethod.Get, path);
        foreach (var row in state.GetProperty("rules").EnumerateArray())
        {
            await env.Ctx.JsonAsync(HttpMethod.Post, path + "/" + row.GetProperty("id").GetString(), new
            {
                action = "trust",
                version = row.GetProperty("version").GetInt32(),
                hash = row.GetProperty("hash").GetString(),
            }, HttpStatusCode.NoContent);
        }

        var catalog = await service.SkillCatalogAsync(env.ProjectId, "explain", "claudeCode");
        Assert.Equal(4, catalog.Count);
        Assert.Equal("Check every edge case and verify error paths.", catalog.Single(e => e.Name == "frontmatter_skill").Description);
        Assert.Equal("First Line Heading", catalog.Single(e => e.Name == "heading_skill").Description);
        Assert.Equal("Fallback Heading After Frontmatter", catalog.Single(e => e.Name == "nodesc_skill").Description);

        var longDesc = catalog.Single(e => e.Name == "long_desc_skill").Description;
        Assert.Equal(AutomationStore.MaxSkillDescriptionLength, longDesc.Length);
        Assert.EndsWith("…", longDesc, StringComparison.Ordinal);

        // Run a real Explain step and inspect the recorded brief in step_runs.
        WorkflowTests.Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Login", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = WorkflowTests.Plan },
            new { match = "Current step: PlanReview.", structured = WorkflowTests.Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Current step: Implement.", structured = new { summary = "Done", filesChanged = Array.Empty<string>() } });
        await WorkflowTests.StartAsync(env);
        await WorkflowTests.MoveToPlanAfterExplainAsync(env);
        await WorkflowTests.WaitAsync(env, "testing/blocked");

        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        await using var conn = await db.OpenReadAsync();
        var explainBrief = await conn.ExecuteScalarAsync<string>(
            "SELECT brief FROM step_runs WHERE ticket_id = @ticket AND step = 'explain' ORDER BY started_at DESC LIMIT 1",
            new { ticket = env.Tickets[0] });
        Assert.NotNull(explainBrief);
        Assert.Contains("kanbanshift_get_skill", explainBrief, StringComparison.Ordinal);
        Assert.Contains("frontmatter_skill (v1): Check every edge case and verify error paths.", explainBrief, StringComparison.Ordinal);
        Assert.Contains("heading_skill (v1): First Line Heading", explainBrief, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_BODY_MARKER_ALPHA", explainBrief, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_BODY_MARKER_BETA", explainBrief, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_BODY_MARKER_GAMMA", explainBrief, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_BODY_MARKER_DELTA", explainBrief, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Migration_0030_adds_workflow_step_to_agent_sessions()
    {
        await using var t = new TestDb();
        var runner = new MigrationRunner(t.Db);
        var all = MigrationRunner.LoadEmbedded();
        var before30 = all.Where(m => m.Version < 30).ToList();

        Assert.Equal(29, (await runner.MigrateAsync(before30)).Count);
        await t.Db.WriteAsync((c, tx) => c.ExecuteAsync(
            """
            INSERT INTO agent_sessions(id, project_id, ticket_id, provider_kind, mode, approval_mode, workspace_path, status, last_seq, created_at, queued_at)
            VALUES ('s-chat', 'p1', 't1', 'claudeCode', 'ask', 'readOnly', 'C:\repo', 'completed', 1, 100, 100)
            """, transaction: tx));

        var upgraded = await runner.MigrateAsync(all);
        Assert.Contains(30, upgraded);
        Assert.Empty(await runner.MigrateAsync(all));

        await using var r = await t.Db.OpenReadAsync();
        var cols = (await r.QueryAsync<string>("SELECT name FROM pragma_table_info('agent_sessions')")).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("workflow_step", cols);
        Assert.Null(await r.ExecuteScalarAsync<string?>("SELECT workflow_step FROM agent_sessions WHERE id = 's-chat'"));
    }
}
