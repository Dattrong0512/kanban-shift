using System.Net;
using System.Text.Json;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>D11: the user approves every reviewed plan before code changes, unless the project turned that off.</summary>
public sealed class PlanApprovalTests
{
    private static void ScriptHappyPath(SessionsTests.Env env) => Script(env.Claude,
        new { match = "Current step: Explain.", structured = new { summary = "Login", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
        new { match = "Current step: Plan.", structured = Plan },
        new { match = "Current step: PlanReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
        new { match = "Current step: Implement.", structured = new { summary = "Done", filesChanged = Array.Empty<string>() } });

    private static string[] Actions(JsonElement w) => [.. w.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()!)];

    [Fact]
    public async Task Reviewed_plan_stops_until_the_user_approves_it()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        ScriptHappyPath(env);
        var path = $"/api/tickets/{env.Tickets[0]}/workflow";
        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);

        var ready = await WaitAsync(env, "planReview/awaitingUser");
        Assert.Equal("approveImplementation", ready.GetProperty("reason").GetString());
        Assert.Contains("approveImplementation", Actions(ready));
        Assert.DoesNotContain("changeCode", Actions(ready));
        Assert.Equal("approved", ready.GetProperty("plan").GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, ready.GetProperty("plan").GetProperty("userApprovedAt").ValueKind);
        Assert.DoesNotContain(await StepRunsAsync(env), s => s.GetProperty("step").GetString() == "implement");

        var bypass = await env.Ctx.JsonAsync(HttpMethod.Post, path + "/changeCode", new { text = "go" }, HttpStatusCode.Conflict);
        Assert.Equal("approval_required", bypass.GetProperty("code").GetString());

        // Asking for a change plans again and waits for a new approval.
        env.Ctx.F.Time.Advance(TimeSpan.FromSeconds(1));
        await env.Ctx.JsonAsync(HttpMethod.Post, path + "/changeScope", new { text = "Also cover lockout" });
        ready = await WaitForPlanVersionAsync(env, 2);
        var request = ready.GetProperty("requests")[0];
        Assert.Equal(("changeScope", "Also cover lockout"), (request.GetProperty("action").GetString(), request.GetProperty("text").GetString()));
        Assert.Contains("approveImplementation", Actions(ready));

        env.Ctx.F.Time.Advance(TimeSpan.FromSeconds(1));
        var approved = await ApprovePlanAsync(env);
        Assert.Equal("implement/running", State(approved));
        Assert.Equal(JsonValueKind.Number, approved.GetProperty("plan").GetProperty("userApprovedAt").ValueKind);
        await WaitAsync(env, "testing/blocked");
        await env.Ctx.JsonAsync(HttpMethod.Post, path + "/approveImplementation", expected: HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Explain_answers_reach_the_plan_and_survive_a_retry()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Login", acceptanceCriteria = Array.Empty<string>(), questions = new[] { "Per IP or per user?" } } },
            new { match = "Current step: Plan.", structured = Plan, delayMs = 30_000 });
        var path = $"/api/tickets/{env.Tickets[0]}/workflow";
        await StartAsync(env);
        await WaitAsync(env, "explain/idle");
        env.Ctx.F.Time.Advance(TimeSpan.FromSeconds(1));
        await env.Ctx.JsonAsync(HttpMethod.Post, path + "/drag", new { column = "plan", text = "Per user." });

        var first = await WaitForPlanRunAsync(env, 1);
        Assert.Equal("Per user.", first.GetProperty("note").GetString());
        await AssertSingleRequestAsync(env, first.GetProperty("id").GetString()!);

        await env.Ctx.JsonAsync(HttpMethod.Post, path + "/cancel");
        await env.Ctx.JsonAsync(HttpMethod.Post, path + "/retry");
        var second = await WaitForPlanRunAsync(env, 2);
        Assert.Equal("Per user.", second.GetProperty("note").GetString());

        // The retry repeats the note, but it is not a second request, and the request outlives the run it came with.
        await AssertSingleRequestAsync(env, first.GetProperty("id").GetString()!);
    }

    private static async Task AssertSingleRequestAsync(SessionsTests.Env env, string stepRunId)
    {
        var request = Assert.Single((await GetAsync(env)).GetProperty("requests").EnumerateArray());
        Assert.Equal((stepRunId, "drag", "Per user."),
            (request.GetProperty("stepRunId").GetString(), request.GetProperty("action").GetString(), request.GetProperty("text").GetString()));
    }

    private static async Task<JsonElement> WaitForPlanRunAsync(SessionsTests.Env env, int attempt)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            var runs = (await GetAsync(env)).GetProperty("steps").EnumerateArray().Where(s =>
                s.GetProperty("step").GetString() == "plan" && s.GetProperty("attempt").GetInt32() == attempt).ToList();
            if (runs.Count > 0)
            {
                return runs[0];
            }

            await Task.Delay(150);
        }

        throw new TimeoutException($"Plan run {attempt} never started.");
    }

    [Fact]
    public async Task Project_can_turn_plan_approval_off()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        ScriptHappyPath(env);
        var settings = $"/api/projects/{env.ProjectId}/workflow-settings";
        Assert.True((await env.Ctx.JsonAsync(HttpMethod.Get, settings)).GetProperty("requirePlanApproval").GetBoolean());
        await env.Ctx.JsonAsync(HttpMethod.Put, settings, new { requirePlanApproval = false });
        Assert.False((await env.Ctx.JsonAsync(HttpMethod.Get, settings)).GetProperty("requirePlanApproval").GetBoolean());

        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        var stopped = await WaitAsync(env, "testing/blocked");
        Assert.Equal(JsonValueKind.Null, stopped.GetProperty("plan").GetProperty("userApprovedAt").ValueKind);
        await env.Ctx.JsonAsync(HttpMethod.Put, "/api/projects/missing/workflow-settings", new { requirePlanApproval = true }, HttpStatusCode.NotFound);
    }

    private static async Task<JsonElement> WaitForPlanVersionAsync(SessionsTests.Env env, int version)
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
}
