using System.Net;
using KanbanShift.Modules.Workflow;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

public sealed class TicketWatcherTest
{
    [Fact]
    public async Task Watcher_is_opt_in_and_auto_plans_stop_at_explicit_approval()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        var watcher = env.Ctx.F.App.Services.GetRequiredService<TicketWatcher>();
        var path = $"/api/tickets/{env.Tickets[0]}/workflow";
        var watch = path + "/watch";
        var defaults = await env.Ctx.JsonAsync(HttpMethod.Get, watch);
        Assert.Equal("disabled", defaults.GetProperty("mode").GetString());
        await env.Ctx.JsonAsync(HttpMethod.Put, watch, new { mode = "auto", minutes = 0, dailyLimit = 1 }, HttpStatusCode.BadRequest);
        Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Login", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = Plan },
            new { match = "Current step: PlanReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Current step: Implement.", structured = new { summary = "Done", filesChanged = Array.Empty<string>() } });
        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        await WaitAsync(env, "testing/blocked");
        await env.Ctx.JsonAsync(HttpMethod.Put, watch, new { mode = "auto", minutes = 5, dailyLimit = 1 });
        env.Ctx.Fake.AddIssue("PROJ-1", "Updated login", WithAc);
        await watcher.CheckDueAsync(default);
        var update = await WaitAsync(env, "testing/awaitingUser");
        var revision = update.GetProperty("revision").GetInt32();
        env.Ctx.Fake.Calls.Clear();
        env.Ctx.F.Time.Advance(TimeSpan.FromMinutes(10));
        await watcher.CheckDueAsync(default);
        var poll = Assert.Single(env.Ctx.Fake.Calls, call => call.Tool == "searchJiraIssuesUsingJql");
        Assert.Equal("key in (PROJ-1) AND updated >= \"-11m\"", poll.Args.GetProperty("jql").GetString());
        Assert.Equal("testing/awaitingUser", State(await GetAsync(env)));
        env.Ctx.F.Time.Advance(TimeSpan.FromMinutes(6));
        await watcher.CheckDueAsync(default);
        var ready = await WaitAsync(env, "planReview/awaitingUser");
        Assert.Equal("approveImplementation", ready.GetProperty("reason").GetString());
        var blocked = await env.Ctx.JsonAsync(HttpMethod.Post, path + "/changeCode", new { text = "go" }, HttpStatusCode.Conflict);
        Assert.Equal("approval_required", blocked.GetProperty("code").GetString());
        var approved = await env.Ctx.JsonAsync(HttpMethod.Post, path + "/approveImplementation");
        Assert.Equal("implement/running", State(approved));
        Assert.Equal(revision + 1, approved.GetProperty("revision").GetInt32());
        await WaitAsync(env, "testing/blocked");
        await env.Ctx.JsonAsync(HttpMethod.Put, watch, new { mode = "disabled", minutes = 5, dailyLimit = 1 });
        env.Ctx.Fake.AddIssue("PROJ-1", "Not imported", WithAc);
        env.Ctx.F.Time.Advance(TimeSpan.FromMinutes(6));
        await watcher.CheckDueAsync(default);
        Assert.Equal("testing/blocked", State(await GetAsync(env)));
    }
}
