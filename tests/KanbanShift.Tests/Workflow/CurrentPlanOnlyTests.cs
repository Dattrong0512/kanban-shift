using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>D16: a ticket stores only its current plan, and the panel lists only the latest run of each step.</summary>
public sealed class CurrentPlanOnlyTests
{
    private sealed record StoredPlan(long Version, string Status, string Created_By);

    private sealed record StoredReview(long Plan_Version, long Revision);

    [Fact]
    public async Task Every_new_plan_replaces_the_older_one_and_versions_keep_increasing()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        var path = $"/api/tickets/{env.Tickets[0]}/workflow";
        Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "x", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new
            {
                match = "Current step: Plan.",
                times = 1,
                structured = new
                {
                    markdown = "## Plan\nfirst",
                    acMapping = new[] { new { criterionId = "AC-1", approach = "a" }, new { criterionId = "AC-2", approach = "b" } },
                    questions = new[] { new { prompt = "Lock the account?", rationale = (string?)null, format = "yesNo", options = Array.Empty<object>(), allowOther = false, minChoices = (int?)null, maxChoices = (int?)null } },
                },
            },
            new { match = "Current step: Plan.", structured = Plan },
            new { match = "Current step: Implement.", structured = new { summary = "Done.", filesChanged = Array.Empty<string>() } });
        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);

        // The Lead asks with v1, so the answer leads to v2. The question that v2 answers stays readable.
        await WaitAsync(env, "plan/awaitingUser");
        await env.Ctx.JsonAsync(HttpMethod.Post, path + "/answer", new { answers = new[] { new { findingId = "F-1", answer = "", optionIds = new[] { "yes" } } } });
        var w = await WaitAsync(env, "testing/blocked");
        Assert.Equal([new StoredPlan(2, "approved", "agent")], await PlansAsync(env));
        Assert.Equal([1, 2], (await PlanChecksAsync(env)).Select(r => r.Plan_Version));

        // One entry per step, although Plan ran twice.
        Assert.Equal(["implement", "plan", "explain"], StepNames(w));
        Assert.Equal(2, w.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("step").GetString() == "plan").GetProperty("attempt").GetInt32());
        Assert.Equal(4, (await StepRunsAsync(env)).Count);

        // A user edit replaces the approved plan.
        await env.Ctx.JsonAsync(HttpMethod.Put, path + "/plan", new { markdown = "## Plan\n1. My own steps" });
        Assert.Equal([new StoredPlan(3, "approved", "user")], await PlansAsync(env));
        await WaitAsync(env, "testing/blocked");
        Assert.Equal([new StoredPlan(3, "approved", "user")], await PlansAsync(env));

        // A new revision: nothing of the older plans and their checks is left.
        await env.Ctx.JsonAsync(HttpMethod.Post, path + "/changeScope", new { text = "Also cover lockout" });
        w = await WaitForPlanAsync(env, 4);
        Assert.Equal([new StoredPlan(4, "approved", "agent")], await PlansAsync(env));
        Assert.Equal([(4, 2)], (await PlanChecksAsync(env)).Select(r => ((int)r.Plan_Version, (int)r.Revision)));

        // Implement of the older revision says nothing about the new plan.
        Assert.Equal(["plan", "explain"], StepNames(w));
    }

    private static string[] StepNames(JsonElement w) => [.. w.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("step").GetString()!)];

    private static async Task<JsonElement> WaitForPlanAsync(SessionsTests.Env env, int version)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            var w = await GetAsync(env);
            if (NeedsPlanApproval(w) && w.GetProperty("plan").GetProperty("version").GetInt32() == version)
            {
                return w;
            }

            await Task.Delay(150);
        }

        throw new TimeoutException($"Plan version {version} never waited for approval.");
    }

    private static async Task<List<StoredPlan>> PlansAsync(SessionsTests.Env env)
    {
        await using var c = await env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>().OpenReadAsync();
        return [.. await c.QueryAsync<StoredPlan>("SELECT version, status, created_by FROM plans WHERE ticket_id = @id ORDER BY version", new { id = env.Tickets[0] })];
    }

    private static async Task<List<StoredReview>> PlanChecksAsync(SessionsTests.Env env)
    {
        await using var c = await env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>().OpenReadAsync();
        return [.. await c.QueryAsync<StoredReview>(
            "SELECT plan_version, revision FROM review_results WHERE ticket_id = @id AND kind = 'plan' ORDER BY rowid", new { id = env.Tickets[0] })];
    }
}
