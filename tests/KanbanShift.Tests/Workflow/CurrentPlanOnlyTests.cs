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

    private sealed record StoredReview(long Plan_Version, long Revision, string Findings_Json);

    [Fact]
    public async Task Every_new_plan_replaces_the_older_one_and_versions_keep_increasing()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        var path = $"/api/tickets/{env.Tickets[0]}/workflow";
        Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "x", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            // Latest first: a resumed reviewer session still holds the older briefs.
            new { match = "Plan to review v5", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Plan to review v4", structured = Review("changes_requested", ("AC-1", "met"), ("AC-2", "not_met")) },
            new { match = "Plan to review v3", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Plan to review v2", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Current step: PlanReview.", structured = Review("changes_requested", ("AC-1", "met"), ("AC-2", "not_met")) },
            new { match = "Current step: Plan.", structured = Plan },
            new { match = "Current step: Implement.", structured = new { summary = "Done.", filesChanged = Array.Empty<string>() } });
        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);

        // The review rejects v1, so the agent writes v2. The verdict that v2 answers stays for the review dialogue.
        var w = await WaitAsync(env, "testing/blocked");
        Assert.Equal([new StoredPlan(2, "approved", "agent")], await PlansAsync(env));
        Assert.Equal([1, 2], (await PlanReviewsAsync(env)).Select(r => r.Plan_Version));

        // One entry per step, although Plan and Plan Review ran twice.
        Assert.Equal(["implement", "planReview", "plan", "explain"], StepNames(w));
        Assert.Equal(2, w.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("step").GetString() == "plan").GetProperty("attempt").GetInt32());
        Assert.Equal(6, (await StepRunsAsync(env)).Count);

        // A user edit replaces the approved plan.
        await env.Ctx.JsonAsync(HttpMethod.Put, path + "/plan", new { markdown = "## Plan\n1. My own steps" });
        Assert.Equal([new StoredPlan(3, "draft", "user")], await PlansAsync(env));
        await WaitAsync(env, "testing/blocked");
        Assert.Equal([new StoredPlan(3, "approved", "user")], await PlansAsync(env));

        // A new revision: nothing of the older plans is left, and finding ids are not used twice.
        await env.Ctx.JsonAsync(HttpMethod.Post, path + "/changeScope", new { text = "Also cover lockout" });
        w = await WaitForPlanAsync(env, 5);
        Assert.Equal([new StoredPlan(5, "approved", "agent")], await PlansAsync(env));
        var reviews = await PlanReviewsAsync(env);
        Assert.Equal([(4, 2), (5, 2)], reviews.Select(r => ((int)r.Plan_Version, (int)r.Revision)));
        Assert.Contains("\"F-2\"", reviews[0].Findings_Json, StringComparison.Ordinal);

        // Implement of the older revision says nothing about the new plan.
        Assert.Equal(["planReview", "plan", "explain"], StepNames(w));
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

    private static async Task<List<StoredReview>> PlanReviewsAsync(SessionsTests.Env env)
    {
        await using var c = await env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>().OpenReadAsync();
        return [.. await c.QueryAsync<StoredReview>(
            "SELECT plan_version, revision, findings_json FROM review_results WHERE ticket_id = @id AND kind = 'plan' ORDER BY rowid", new { id = env.Tickets[0] })];
    }
}
