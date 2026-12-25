using System.Net;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers.Agents;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Workflow;

namespace KanbanShift.Tests;

/// <summary>Model and reasoning-effort validation, CLI flag wiring, migrations 0033/0034, and end-to-end persistence.</summary>
public sealed class ModelEffortTests
{
    private static readonly string Workspace = TestOs.Rooted(@"C:\ks\wt\p1\PROJ-1");

    private static ResolvedProfile Profile(ProviderKind kind) =>
        new(kind, $@"C:\bin\{kind}.exe", "prof-1", ProfileAuthMode.Subscription, null,
            kind == ProviderKind.Codex ? "gpt-6.2-sol" : "sonnet", null);

    [Theory]
    [InlineData("minimal", true)]
    [InlineData("low", true)]
    [InlineData("medium", true)]
    [InlineData("high", true)]
    [InlineData("xhigh", true)]
    [InlineData("max", true)]
    [InlineData("ultra", true)]
    [InlineData("persistent", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("HIGH", false)]
    [InlineData("--high", false)]
    [InlineData("low high", false)]
    [InlineData("high1", false)]
    [InlineData("abcdefghijklmnopq", false)]
    public void Effort_levels_accept_only_short_lowercase_words(string? value, bool expected)
    {
        Assert.Equal(expected, EffortLevels.IsValid(value));
    }

    [Fact]
    public void Workflow_agent_model_and_effort_helpers_reject_flags_and_empty_values()
    {
        Assert.Equal("opus", WorkflowEngine.AgentModel(" opus "));
        Assert.Null(WorkflowEngine.AgentModel(""));
        Assert.Null(WorkflowEngine.AgentModel("   "));
        Assert.Null(WorkflowEngine.AgentModel("--model"));
        Assert.Null(WorkflowEngine.AgentModel(new string('a', 101)));

        Assert.Equal("high", WorkflowEngine.AgentEffort(" high "));
        Assert.Null(WorkflowEngine.AgentEffort("HIGH"));
        Assert.Null(WorkflowEngine.AgentEffort("--effort"));
    }

    [Fact]
    public void Claude_build_arguments_passes_effort_only_when_valid()
    {
        var withEffort = new AgentSessionSpec("s1", Workspace, AgentMode.Ask, Profile(ProviderKind.ClaudeCode), "opus",
            null, null, null, null, null, ApprovalMode.ReadOnly, "high");
        var args = ClaudeCodeAgent.BuildArguments(withEffort, "cli-1", @"C:\tmp\mcp.json");
        var effortIndex = args.IndexOf("--effort");
        Assert.True(effortIndex >= 0);
        Assert.Equal("high", args[effortIndex + 1]);

        var invalidEffort = withEffort with { Effort = "--bad" };
        var argsInvalid = ClaudeCodeAgent.BuildArguments(invalidEffort, "cli-1", @"C:\tmp\mcp.json");
        Assert.DoesNotContain("--effort", argsInvalid);

        var noEffort = withEffort with { Effort = null };
        var argsNone = ClaudeCodeAgent.BuildArguments(noEffort, "cli-1", @"C:\tmp\mcp.json");
        Assert.DoesNotContain("--effort", argsNone);
    }

    [Fact]
    public void Codex_turn_start_params_includes_effort_only_when_valid()
    {
        var withEffort = new AgentSessionSpec("s1", Workspace, AgentMode.Ask, Profile(ProviderKind.Codex), "gpt-6.2-sol",
            null, null, null, null, null, ApprovalMode.ReadOnly, "xhigh");
        var parameters = CodexAgent.BuildTurnStartParams(withEffort, "thread-1", "Check this", ApprovalMode.ReadOnly);
        Assert.Equal("xhigh", parameters["effort"]?.GetValue<string>());
        Assert.Equal("auto", parameters["summary"]?.GetValue<string>());

        var invalidEffort = withEffort with { Effort = "BAD!" };
        var paramsInvalid = CodexAgent.BuildTurnStartParams(invalidEffort, "thread-1", "Check this", ApprovalMode.ReadOnly);
        Assert.Null(paramsInvalid["effort"]);

        var noEffort = withEffort with { Effort = null };
        var paramsNone = CodexAgent.BuildTurnStartParams(noEffort, "thread-1", "Check this", ApprovalMode.ReadOnly);
        Assert.Null(paramsNone["effort"]);

        // Runtime overrides from PATCH /api/sessions/{id}/settings apply to turn/start params.
        var overridden = CodexAgent.BuildTurnStartParams(withEffort, "thread-1", "Check this", ApprovalMode.ReadOnly,
            modelOverride: "gpt-6.2-mini", effortOverride: "low", hasModelOverride: true, hasEffortOverride: true);
        Assert.Equal("gpt-6.2-mini", overridden["model"]?.GetValue<string>());
        Assert.Equal("low", overridden["effort"]?.GetValue<string>());

        var cleared = CodexAgent.BuildTurnStartParams(withEffort, "thread-1", "Check this", ApprovalMode.ReadOnly,
            modelOverride: null, effortOverride: null, hasModelOverride: true, hasEffortOverride: true);
        Assert.Null(cleared["model"]);
        Assert.Null(cleared["effort"]);
    }

    [Fact]
    public async Task Migrations_0033_and_0034_apply_cleanly_on_fresh_and_upgraded_databases()
    {
        await using var t = new TestDb();
        var runner = new MigrationRunner(t.Db);
        var all = MigrationRunner.LoadEmbedded();
        var through32 = all.Where(m => m.Version <= 32).ToList();

        Assert.Equal(32, (await runner.MigrateAsync(through32)).Count);
        var upgraded = await runner.MigrateAsync(all);
        Assert.Contains(33, upgraded);
        Assert.Contains(34, upgraded);
        Assert.Empty(await runner.MigrateAsync(all));

        await using var r = await t.Db.OpenReadAsync();
        var sessionCols = (await r.QueryAsync<string>("SELECT name FROM pragma_table_info('agent_sessions')")).ToHashSet(StringComparer.Ordinal);
        var workflowCols = (await r.QueryAsync<string>("SELECT name FROM pragma_table_info('ticket_workflow')")).ToHashSet(StringComparer.Ordinal);
        var providerCols = (await r.QueryAsync<string>("SELECT name FROM pragma_table_info('providers')")).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("effort", sessionCols);
        Assert.Contains("code_model", workflowCols);
        Assert.Contains("code_effort", workflowCols);
        Assert.Contains("review_model", workflowCols);
        Assert.Contains("review_effort", workflowCols);
        Assert.Contains("base_branch", workflowCols);
        Assert.Contains("base_sha", workflowCols);
        Assert.Contains("cli_file_size", providerCols);
        Assert.Contains("cli_mtime_ms", providerCols);
        Assert.Contains("probe_schema_version", providerCols);
        Assert.Contains(38, upgraded);
    }

    [Fact]
    public async Task Session_persists_effort_passes_cli_flag_and_rejects_invalid_effort()
    {
        await using var env = await SessionsTests.SetupAsync();

        var bad = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", new
        {
            provider = "claudeCode",
            mode = "ask",
            text = "Hello",
            effort = "--injected",
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_effort", bad.GetProperty("code").GetString());

        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", new
        {
            provider = "claudeCode",
            mode = "ask",
            text = "Explain effort",
            model = "opus",
            effort = "high",
        });
        var id = started.GetProperty("id").GetString()!;
        Assert.Equal("opus", started.GetProperty("model").GetString());
        Assert.Equal("high", started.GetProperty("effort").GetString());

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var detail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{id}");
            if (detail.GetProperty("session").GetProperty("status").GetString() == "idle")
            {
                Assert.Equal("high", detail.GetProperty("session").GetProperty("effort").GetString());
                break;
            }

            await Task.Delay(100);
        }

        var spawns = env.Claude.Log()
            .Select(e => e["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList())
            .Where(a => a.Contains("-p") && a.Contains("--model"))
            .ToList();
        Assert.Contains(spawns, a =>
        {
            var mIdx = a.IndexOf("--model");
            var eIdx = a.IndexOf("--effort");
            return mIdx >= 0 && mIdx + 1 < a.Count && a[mIdx + 1] == "opus"
                   && eIdx >= 0 && eIdx + 1 < a.Count && a[eIdx + 1] == "high";
        });
    }

    [Fact]
    public async Task Workflow_start_forwards_code_and_review_model_and_effort_to_step_sessions()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new { name = "check", command = "echo ok", timeoutSeconds = 30, required = true });
        WorkflowTests.Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Explained.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = WorkflowTests.Plan },
            new { match = "Current step: Implement.", structured = new { summary = "Implemented.", filesChanged = Array.Empty<string>() } });
        WorkflowTests.Script(env.Codex,
            new { match = "Current step: CodeReview.", structured = WorkflowTests.Review("approved", ("AC-1", "met"), ("AC-2", "met")) });

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/start", new
        {
            workspaceMode = "worktree",
            reuseExisting = false,
            codeProvider = "claudeCode",
            reviewProvider = "codex",
            codeModel = "opus",
            codeEffort = "high",
            reviewModel = "gpt-6.2-mini",
            reviewEffort = "medium",
        });
        await WorkflowTests.MoveToPlanAfterExplainAsync(env);

        await WorkflowTests.WaitAsync(env, "done/idle");

        var sessions = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/sessions");
        var list = sessions.EnumerateArray().ToList();
        var claudeSessions = list.Where(s => s.GetProperty("provider").GetString() == "claudeCode").ToList();
        var codexSessions = list.Where(s => s.GetProperty("provider").GetString() == "codex").ToList();

        Assert.NotEmpty(claudeSessions);
        Assert.All(claudeSessions, s =>
        {
            Assert.Equal("opus", s.GetProperty("model").GetString());
            Assert.Equal("high", s.GetProperty("effort").GetString());
        });

        Assert.NotEmpty(codexSessions);
        Assert.All(codexSessions, s =>
        {
            Assert.Equal("gpt-6.2-mini", s.GetProperty("model").GetString());
            Assert.Equal("medium", s.GetProperty("effort").GetString());
        });
    }

    [Fact]
    public async Task Workflow_start_with_same_as_code_agent_keeps_independent_review_model_and_effort_and_persists_base()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new { name = "check", command = "echo ok", timeoutSeconds = 30, required = true });
        WorkflowTests.Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Explained.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = WorkflowTests.Plan },
            new { match = "Current step: Implement.", structured = new { summary = "Implemented.", filesChanged = Array.Empty<string>() } },
            new { match = "Current step: CodeReview.", structured = WorkflowTests.Review("approved", ("AC-1", "met"), ("AC-2", "met")) });

        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/start", new
        {
            workspaceMode = "worktree",
            reuseExisting = false,
            codeProvider = "claudeCode",
            codeModel = "sonnet",
            codeEffort = "low",
            reviewModel = "opus",
            reviewEffort = "max",
        });
        await WorkflowTests.MoveToPlanAfterExplainAsync(env);

        Assert.Equal("main", started.GetProperty("baseBranch").GetString());
        var baseSha = started.GetProperty("baseSha").GetString();
        Assert.NotNull(baseSha);
        Assert.Equal(40, baseSha.Length);
        Assert.Equal("opus", started.GetProperty("reviewModel").GetString());
        Assert.Equal("max", started.GetProperty("reviewEffort").GetString());

        await WorkflowTests.WaitAsync(env, "done/idle");

        var sessions = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/sessions");
        var list = sessions.EnumerateArray().ToList();
        var review = Assert.Single(list, s => s.GetProperty("workflowStep").GetString() == "codeReview");
        Assert.Equal("opus", review.GetProperty("model").GetString());
        Assert.Equal("max", review.GetProperty("effort").GetString());

        var codeSteps = list.Where(s => s.GetProperty("workflowStep").GetString() is "explain" or "plan" or "implement").ToList();
        Assert.NotEmpty(codeSteps);
        Assert.All(codeSteps, s =>
        {
            Assert.Equal("sonnet", s.GetProperty("model").GetString());
            Assert.Equal("low", s.GetProperty("effort").GetString());
        });
    }
}
