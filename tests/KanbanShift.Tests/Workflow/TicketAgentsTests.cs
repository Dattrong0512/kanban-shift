using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>GET /api/tickets/{ticketId}/agents: current-revision sessions, team tree, costs, worker counts and Lead switch usage.</summary>
public sealed class TicketAgentsTests
{
    private static Task<JsonElement> GetAgentsAsync(SessionsTests.Env env, int ticket = 0, HttpStatusCode expected = HttpStatusCode.OK) =>
        env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[ticket]}/agents", expected: expected);

    [Fact]
    public async Task Backlog_ticket_returns_empty_agents_and_unknown_ticket_returns_not_found()
    {
        await using var env = await SessionsTests.SetupAsync(TeamScript.NoLimits(), description: WithAc);

        var agents = await GetAgentsAsync(env);
        Assert.Equal(env.Tickets[0], agents.GetProperty("ticketId").GetString());
        Assert.Equal(1, agents.GetProperty("revision").GetInt32());
        Assert.Equal("backlog", agents.GetProperty("column").GetString());
        Assert.Empty(agents.GetProperty("agents").EnumerateArray());
        Assert.Equal(0, agents.GetProperty("totals").GetProperty("sessions").GetInt32());
        Assert.Equal(JsonValueKind.Null, agents.GetProperty("totals").GetProperty("estimatedCostUsd").ValueKind);
        Assert.Equal((0, 0), (agents.GetProperty("workers").GetProperty("used").GetInt32(), agents.GetProperty("workers").GetProperty("limit").GetInt32()));
        Assert.Empty(agents.GetProperty("switches").EnumerateArray());

        await env.Ctx.JsonAsync(HttpMethod.Get, "/api/tickets/missing-ticket/agents", expected: HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Team_run_returns_newest_step_first_with_workers_clarifications_failed_attempts_and_totals()
    {
        await using var env = await SessionsTests.SetupAsync(TeamScript.NoLimits(), description: WithAc);
        await TeamScript.VerifyAsync(env, "one/a.txt", "two/b.txt");
        Script(env.Claude,
            TeamScript.Split(TeamScript.Part(1, "one/"), TeamScript.Part(2, "two/")),
            TeamScript.Asks(1, "Which field name should we use?"),
            TeamScript.Clarify("Field name", "Use userEmail", assumption: true),
            TeamScript.Worker(1, "one/a.txt", "userEmail"),
            TeamScript.Finish(new Dictionary<string, string> { ["two/b.txt"] = "lead finished part 2" }),
            TeamScript.CodeReview(TeamScript.Approved));
        Script(env.Codex, TeamScript.Worker(2, "two/partial.txt", "half", times: 2, fail: "error"));

        await TeamScript.StartAsync(env, TeamScript.Team(TeamScript.Manual("claudeCode", "codex")));
        await WaitAsync(env, "done/idle");

        var dto = await GetAgentsAsync(env);
        Assert.Equal(1, dto.GetProperty("revision").GetInt32());
        Assert.Equal((2, 2), (dto.GetProperty("workers").GetProperty("used").GetInt32(), dto.GetProperty("workers").GetProperty("limit").GetInt32()));

        var rows = dto.GetProperty("agents").EnumerateArray().ToList();
        Assert.True(rows.Count >= 6);

        // Newest step first: Code Review appears before Implement.
        var firstReviewIdx = rows.FindIndex(r => r.GetProperty("step").GetString() == "codeReview");
        var firstImplIdx = rows.FindIndex(r => r.GetProperty("step").GetString() == "implement");
        Assert.True(firstReviewIdx >= 0 && firstImplIdx > firstReviewIdx);

        // Split, worker clarification, retry and failed attempts are all visible.
        Assert.Contains(rows, r => r.GetProperty("role").GetString() == "split" && r.GetProperty("status").GetString() == "succeeded");
        var clarify = Assert.Single(rows, r => r.GetProperty("role").GetString() == "clarify");
        Assert.Equal(1, clarify.GetProperty("position").GetInt32());
        Assert.Contains("Asked the Lead: Which field name should we use?", clarify.GetProperty("taskTitle").GetString(), StringComparison.Ordinal);
        Assert.Equal("Use userEmail", clarify.GetProperty("summary").GetString());

        var worker1 = rows.Last(r => r.GetProperty("role").GetString() == "worker" && r.GetProperty("position").GetInt32() == 1);
        Assert.Equal("Part 1", worker1.GetProperty("taskTitle").GetString());
        Assert.Equal(["one/"], worker1.GetProperty("paths").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(["one/a.txt"], worker1.GetProperty("changedFiles").EnumerateArray().Select(p => p.GetString()));

        var worker2Attempts = rows.Where(r => r.GetProperty("role").GetString() == "worker" && r.GetProperty("position").GetInt32() == 2).ToList();
        Assert.Equal(2, worker2Attempts.Count);
        Assert.All(worker2Attempts, a =>
        {
            Assert.Equal("failed", a.GetProperty("status").GetString());
            Assert.False(string.IsNullOrWhiteSpace(a.GetProperty("detail").GetString()));
        });

        // Totals sum every returned row and never guess cost when unknown.
        var totals = dto.GetProperty("totals");
        Assert.Equal(rows.Count, totals.GetProperty("sessions").GetInt32());
        Assert.Equal(rows.Sum(r => r.GetProperty("inputTokens").GetInt64()), totals.GetProperty("inputTokens").GetInt64());
        Assert.Equal(rows.Sum(r => r.GetProperty("outputTokens").GetInt64()), totals.GetProperty("outputTokens").GetInt64());
        Assert.Equal(rows.Sum(r => r.GetProperty("cachedTokens").GetInt64()), totals.GetProperty("cachedTokens").GetInt64());
        Assert.Equal(rows.Sum(r => r.GetProperty("totalTokens").GetInt64()), totals.GetProperty("totalTokens").GetInt64());

        // Codex fake CLI uses an unpriced default model, so estimatedCostUsd stays null rather than being guessed.
        Assert.All(worker2Attempts, a => Assert.Equal(JsonValueKind.Null, a.GetProperty("estimatedCostUsd").ValueKind));

        await TeamScript.AssertNothingLeftAsync(env);
    }

    [Fact]
    public async Task Lead_switches_report_usage_before_and_after_and_new_revision_excludes_old_steps()
    {
        await using var env = await SessionsTests.SetupAsync(TeamScript.NoLimits(), description: WithAc);
        Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Sign-in form.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = Plan });
        Script(env.Codex, new { match = "Current step: Plan.", structured = Plan });

        await StartAsync(env);
        await WaitAsync(env, "explain/idle");

        // Switch the Lead from Claude to Codex before Plan.
        await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{env.Tickets[0]}/workflow/lead", TeamScript.Agent("codex"));
        await MoveToPlanAfterExplainAsync(env);
        await WaitAsync(env, "plan/awaitingUser");

        var rev1 = await GetAgentsAsync(env);
        Assert.Equal(1, rev1.GetProperty("revision").GetInt32());
        Assert.Equal(["plan", "explain"], rev1.GetProperty("agents").EnumerateArray().Select(a => a.GetProperty("step").GetString()));

        var sw = Assert.Single(rev1.GetProperty("switches").EnumerateArray());
        Assert.Equal("applied", sw.GetProperty("status").GetString());
        Assert.Equal("claudeCode", sw.GetProperty("from").GetProperty("provider").GetString());
        Assert.Equal("codex", sw.GetProperty("to").GetProperty("provider").GetString());
        Assert.Equal(1, sw.GetProperty("usageBefore").GetProperty("sessions").GetInt32());
        Assert.Equal(1, sw.GetProperty("usageAfter").GetProperty("sessions").GetInt32());
        Assert.True(sw.GetProperty("usageBefore").GetProperty("totalTokens").GetInt64() > 0);
        Assert.True(sw.GetProperty("usageAfter").GetProperty("totalTokens").GetInt64() > 0);

        // Starting revision 2 (changeScope) returns only revision 2 runs in agents, while Lead switches remain visible.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/changeScope", new { text = "Also log sign-in attempts." });
        await WaitAsync(env, "plan/awaitingUser");

        var rev2 = await GetAgentsAsync(env);
        Assert.Equal(2, rev2.GetProperty("revision").GetInt32());
        Assert.Equal(["plan"], rev2.GetProperty("agents").EnumerateArray().Select(a => a.GetProperty("step").GetString()));
        Assert.Single(rev2.GetProperty("switches").EnumerateArray());
    }

    [Fact]
    public async Task Formal_and_browser_qa_sessions_in_current_revision_are_mapped_to_their_roles()
    {
        await using var env = await SessionsTests.SetupAsync(TeamScript.NoLimits(), description: WithAc);
        Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Sign-in form.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } });
        await StartAsync(env);
        await WaitAsync(env, "explain/idle");

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>().WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(
                """
                INSERT INTO agent_sessions(id, project_id, ticket_id, provider_kind, model, mode, workspace_path, status, last_seq, created_at, queued_at, started_at, ended_at, approval_mode, agent_role)
                VALUES ('sess-formal', @projectId, @ticketId, 'claudeCode', 'unknown-custom-model', 'review', 'C:\tmp', 'completed', 1, @now, @now, @now, @now, 'readOnly', 'formal'),
                       ('sess-qa', @projectId, @ticketId, 'codex', 'unknown-custom-model', 'review', 'C:\tmp', 'completed', 1, @now + 10, @now + 10, @now + 10, @now + 10, 'readOnly', 'evidence')
                """,
                new { projectId = env.ProjectId, ticketId = env.Tickets[0], now }, tx);
        });

        var dto = await GetAgentsAsync(env);
        var roles = dto.GetProperty("agents").EnumerateArray().Select(a => a.GetProperty("role").GetString()).ToList();
        Assert.Contains("formal", roles);
        Assert.Contains("browserQa", roles);

        var formal = dto.GetProperty("agents").EnumerateArray().First(a => a.GetProperty("role").GetString() == "formal");
        Assert.Equal(JsonValueKind.Null, formal.GetProperty("estimatedCostUsd").ValueKind);
    }
}
