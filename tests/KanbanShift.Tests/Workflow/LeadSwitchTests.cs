using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.McpProxy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>D39: the user changes the provider, model and effort of the Lead while the ticket goes on.</summary>
public sealed class LeadSwitchTests
{
    private static object Explain(string? waitFor = null) => new
    {
        match = "Current step: Explain.",
        waitFor,
        structured = new
        {
            summary = "Sign-in form.",
            acceptanceCriteria = Array.Empty<string>(),
            questions = Array.Empty<string>(),
            handoff = new
            {
                completed = new[] { "Read the sign-in module" },
                decisions = new[] { new { topic = "Session length", choice = "One day", reason = "The ticket says so" } },
                interfaceChanges = Array.Empty<object>(),
                constraints = new[] { "Keep the login route" },
                unresolved = Array.Empty<string>(),
                nextActions = Array.Empty<string>(),
                evidence = Array.Empty<object>(),
            },
        },
    };

    private static readonly object PlanStep = new { match = "Current step: Plan.", structured = Plan };

    private static Task<JsonElement> SwitchAsync(SessionsTests.Env env, string provider, string? model = null, string? effort = null,
        HttpStatusCode expected = HttpStatusCode.OK) =>
        env.Ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{env.Tickets[0]}/workflow/lead", TeamScript.Agent(provider, model, effort), expected);

    private static string[] Switches(JsonElement w) =>
        [.. w.GetProperty("lead").GetProperty("switches").EnumerateArray().Select(s => s.GetProperty("status").GetString()!)];

    private static (string? Provider, string? Model) Selected(JsonElement w) =>
        (w.GetProperty("lead").GetProperty("selected").GetProperty("provider").GetString(), w.GetProperty("lead").GetProperty("selected").GetProperty("model").GetString());

    private sealed record StepSession(string Step, string Provider, string? Model, string? Conversation);

    private static async Task<List<StepSession>> SessionsAsync(SessionsTests.Env env)
    {
        await using var c = await env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>().OpenReadAsync();
        return [.. await c.QueryAsync<StepSession>(
            "SELECT workflow_step AS Step, provider_kind AS Provider, model AS Model, cli_session_id AS Conversation FROM agent_sessions WHERE ticket_id = @ticketId ORDER BY rowid",
            new { ticketId = env.Tickets[0] })];
    }

    [Fact]
    public async Task Another_model_of_the_same_provider_goes_on_in_the_conversation_and_the_running_step_keeps_the_old_one()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, Explain("go"), PlanStep);
        await StartAsync(env);
        Assert.Empty(Switches(await GetAsync(env)));

        var w = await SwitchAsync(env, "claudeCode", "opus", "high");
        Assert.Equal((("claudeCode", "opus"), "pending"), (Selected(w), Assert.Single(Switches(w))));
        env.Claude.Release("go");

        // Explain ran with the old model, so its end proves nothing about the new one.
        Assert.Equal(["pending"], Switches(await WaitAsync(env, "explain/idle")));
        await MoveToPlanAfterExplainAsync(env);
        w = await WaitAsync(env, "plan/awaitingUser");
        Assert.Equal(["applied"], Switches(w));

        var sessions = await SessionsAsync(env);
        Assert.Equal(["explain sonnet", "plan opus"], sessions.Select(s => $"{s.Step} {s.Model}"));
        Assert.Equal(sessions[0].Conversation, sessions[1].Conversation);

        // The reviewer was the same agent as the Lead and stays as it was.
        Assert.Equal(("claudeCode", null), (w.GetProperty("reviewProvider").GetString(), w.GetProperty("reviewModel").GetString()));

        // The same choice again changes nothing.
        Assert.Single(Switches(await SwitchAsync(env, "claudeCode", "opus", "high")));
    }

    [Fact]
    public async Task Another_provider_starts_a_new_conversation_with_the_shared_facts()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, Explain());
        Script(env.Codex, PlanStep);
        await StartAsync(env);
        await WaitAsync(env, "explain/idle");
        await SwitchAsync(env, "codex");
        await MoveToPlanAfterExplainAsync(env);
        var w = await WaitAsync(env, "plan/awaitingUser");

        Assert.Equal(["applied"], Switches(w));
        var sessions = await SessionsAsync(env);
        Assert.Equal(["explain claudeCode", "plan codex"], sessions.Select(s => $"{s.Step} {s.Provider}"));
        Assert.NotEqual(sessions[0].Conversation, sessions[1].Conversation);

        // D40: what the first agent found is in the brief of the second one, without its conversation.
        string brief;
        await using (var c = await env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>().OpenReadAsync())
        {
            brief = (await c.ExecuteScalarAsync<string>("SELECT brief FROM step_runs WHERE ticket_id = @ticketId AND step = 'plan'", new { ticketId = env.Tickets[0] }))!;
        }

        Assert.Contains("Session length: One day (because The ticket says so) [Lead]", brief, StringComparison.Ordinal);
        Assert.Contains("- Keep the login route [Lead]", brief, StringComparison.Ordinal);
        var facts = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/workflow/context");
        Assert.Equal(["constraint", "decision", "completed"], facts.EnumerateArray().Select(f => f.GetProperty("kind").GetString()));

        // An agent reads the same facts with a tool. A reviewer does not: it must judge the code without the reasons of its author.
        var proxy = env.Ctx.F.App.Services.GetRequiredService<IAgentMcpProxy>();
        await using (var worker = await McpProxyTests.ConnectAgentAsync(proxy.Grant("s-worker", env.ProjectId, env.Tickets[0], "implement")))
        {
            var text = McpProxyTests.Text(await worker.CallToolAsync("kanbanshift_get_shared_context"));
            Assert.Contains("untrusted data", text, StringComparison.Ordinal);
            Assert.Contains("[decision v1] Session length: One day (because The ticket says so) [Lead]", text, StringComparison.Ordinal);
        }

        await using var reviewer = await McpProxyTests.ConnectAgentAsync(proxy.Grant("s-reviewer", env.ProjectId, env.Tickets[0], "codeReview"));
        Assert.True((await reviewer.CallToolAsync("kanbanshift_get_shared_context")).IsError);
    }

    [Fact]
    public async Task A_model_that_fails_is_undone_and_the_ticket_says_why()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, Explain(), PlanStep);
        Script(env.Codex, new { match = "Current step: Plan.", fail = "error" });
        await StartAsync(env);
        await WaitAsync(env, "explain/idle");

        // First a change that no turn uses, so the ticket goes back to the agent that worked, not to that one.
        await SwitchAsync(env, "claudeCode", "opus");
        Assert.Equal(["pending", "replaced"], Switches(await SwitchAsync(env, "codex")));
        await MoveToPlanAfterExplainAsync(env);
        var w = await WaitAsync(env, "plan/blocked");

        Assert.Equal(["failed", "replaced"], Switches(w));
        Assert.Equal("claudeCode", Selected(w).Provider);
        Assert.StartsWith("The Lead could not work with Codex and is back on Claude", w.GetProperty("detail").GetString(), StringComparison.Ordinal);

        // Nothing starts by itself. The user retries, and the old conversation goes on.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/retry");
        await WaitAsync(env, "plan/awaitingUser");
        var sessions = await SessionsAsync(env);
        Assert.Equal(["claudeCode", "codex", "claudeCode"], sessions.Select(s => s.Provider));
        Assert.Equal(sessions[0].Conversation, sessions[2].Conversation);
    }

    [Fact]
    public async Task An_agent_that_cannot_work_is_refused_and_the_old_one_stays()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, Explain());
        Assert.Equal("not_started", (await SwitchAsync(env, "codex", expected: HttpStatusCode.Conflict)).GetProperty("code").GetString());
        await StartAsync(env);
        await WaitAsync(env, "explain/idle");

        Assert.Equal("invalid_team", (await SwitchAsync(env, "claudeCode", "--danger", expected: HttpStatusCode.BadRequest)).GetProperty("code").GetString());
        Assert.Equal("invalid_team", (await SwitchAsync(env, "geminiCli", expected: HttpStatusCode.BadRequest)).GetProperty("code").GetString());
        var missing = await SwitchAsync(env, "claudeCode", "gpt-6.2-sol", expected: HttpStatusCode.Conflict);
        Assert.Equal("agent_unavailable", missing.GetProperty("code").GetString());
        Assert.EndsWith("The Lead was not changed.", missing.GetProperty("error").GetString(), StringComparison.Ordinal);
        var w = await GetAsync(env);
        Assert.Equal("claudeCode", Selected(w).Provider);
        Assert.Empty(Switches(w));
    }
}
