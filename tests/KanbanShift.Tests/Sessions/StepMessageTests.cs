using System.Net;
using System.Text.Json;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>D8: a message can go into whatever runs on the ticket, a chat turn or a workflow step, without waiting for it to end.</summary>
public sealed class StepMessageTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(45);

    private static async Task<JsonElement> WaitForAsync(SessionsTests.Env env, string sessionId, Func<JsonElement, bool> done, string what)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        JsonElement detail = default;
        while (DateTime.UtcNow < deadline)
        {
            detail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{sessionId}");
            if (done(detail))
            {
                return detail;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Session {sessionId} never reached: {what}. Last: {detail.GetRawText()}");
    }

    private static string Status(JsonElement detail) => detail.GetProperty("session").GetProperty("status").GetString()!;

    private static List<JsonElement> Events(JsonElement detail, string type) =>
        [.. detail.GetProperty("events").EnumerateArray().Where(e => e.GetProperty("type").GetString() == type)];

    private static bool Answered(JsonElement detail, string text) =>
        detail.GetProperty("messages").EnumerateArray().Any(m =>
            m.GetProperty("role").GetString() == "assistant" && m.GetProperty("content").GetString()!.Contains(text, StringComparison.Ordinal));

    private static Task<JsonElement> SendNowAsync(SessionsTests.Env env, string sessionId, string text, HttpStatusCode expected = HttpStatusCode.OK) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{sessionId}/messages", new
        {
            text,
            delivery = "now",
        }, expected);

    private static async Task<List<JsonElement>> StepMessagesAsync(SessionsTests.Env env, int ticket = 0) =>
        [.. (await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[ticket]}/sessions/step-messages")).EnumerateArray()];

    [Fact]
    public async Task A_chat_message_interrupts_Claude_and_goes_into_the_running_Codex_turn()
    {
        await using var env = await SessionsTests.SetupAsync(tickets: 2);
        async Task<string> StartAsync(string provider, int ticket)
        {
            var id = (await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[ticket]}/sessions", new
            {
                provider,
                mode = "ask",
                text = "[slow] first",
            })).GetProperty("id").GetString()!;
            await WaitForAsync(env, id, d => Status(d) == "running" && Answered(d, "Echo"), "first turn streaming");
            return id;
        }

        var ids = await Task.WhenAll(StartAsync("claudeCode", 0), StartAsync("codex", 1));
        await SendNowAsync(env, ids[0], "Use tabs");
        await SendNowAsync(env, ids[1], "Use tabs");

        var claude = await WaitForAsync(env, ids[0], d => Status(d) == "idle" && Events(d, "turnCompleted").Count == 2, "Claude answered the message");
        Assert.Equal("interrupted", Events(claude, "turnCompleted")[0].GetProperty("data").GetProperty("status").GetString());
        Assert.True(Answered(claude, "Echo: Use tabs"));

        var codex = await WaitForAsync(env, ids[1], d => Status(d) == "idle", "Codex finished the steered turn");
        Assert.True(Answered(codex, "STEERED: Use tabs"));
        Assert.Single(Events(codex, "turnCompleted"));
        Assert.Empty(await StepMessagesAsync(env));
    }

    [Fact]
    public async Task A_message_replaces_the_question_the_agent_is_waiting_on()
    {
        await using var env = await SessionsTests.SetupAsync();
        var sessions = env.Ctx.F.App.Services.GetRequiredService<ISessions>();
        var step = await sessions.StartAsync(new StartSessionRequest(env.Tickets[0], ProviderKind.Codex, AgentMode.Write, "Run [approval:make deploy]")
        {
            WorkflowStep = "implement",
            ApprovalMode = ApprovalMode.Ask,
        }, TestContext.Current.CancellationToken);
        await WaitForAsync(env, step.Id, d => Status(d) == "awaitingApproval", "a question on screen");

        await SendNowAsync(env, step.Id, "Skip the deploy");
        var detail = await WaitForAsync(env, step.Id, d => Status(d) == "idle" && Answered(d, "Skip the deploy"), "the message was answered");
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("session").GetProperty("pendingApproval").ValueKind);
        Assert.Equal("expired", Assert.Single(Events(detail, "approvalResolved")).GetProperty("data").GetProperty("decision").GetString());

        var message = Assert.Single(await StepMessagesAsync(env));
        Assert.Equal("implement", message.GetProperty("step").GetString());
        Assert.Equal("Skip the deploy", message.GetProperty("text").GetString());

        // Nothing runs any more: the workflow is about to close this session.
        var refused = await SendNowAsync(env, step.Id, "Too late", HttpStatusCode.Conflict);
        Assert.Equal("step_finished", refused.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("claudeCode")]
    [InlineData("codex")]
    public async Task A_message_into_Implement_is_followed_and_the_step_still_finishes(string provider)
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        var agent = provider == "codex" ? env.Codex : env.Claude;
        var result = new { summary = "Added login.", filesChanged = new[] { "login.txt" } };
        Script(agent,
            new { match = "Current step: Explain.", structured = new { summary = "Login", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = Plan },
            new { match = "Current step: PlanReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Name the file login.txt", structured = result, writeFiles = new Dictionary<string, string> { ["login.txt"] = "ok" } },
            new { match = "Current step: Implement.", structured = result, delayMs = 30_000 },
            new { match = "Current step: CodeReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) });

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/start", new
        {
            workspaceMode = "worktree",
            reuseExisting = false,
            codeProvider = provider,
        });
        await MoveToPlanAfterExplainAsync(env);
        await WaitAsync(env, "implement/running");
        string? sessionId = null;
        var deadline = DateTime.UtcNow + WaitLimit;
        while (sessionId is null && DateTime.UtcNow < deadline)
        {
            sessionId = (await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/sessions")).EnumerateArray()
                .Where(s => s.GetProperty("workflowStep").GetString() == "implement" && s.GetProperty("status").GetString() == "running")
                .Select(s => s.GetProperty("id").GetString()).FirstOrDefault();
            await Task.Delay(100);
        }

        Assert.NotNull(sessionId);
        await SendNowAsync(env, sessionId, "Name the file login.txt");
        await WaitAsync(env, "testing/blocked");

        // One run of the step, and the message is part of the ticket's history without the note KanbanShift added for the agent.
        var run = Assert.Single(await StepRunsAsync(env), r => r.GetProperty("step").GetString() == "implement");
        Assert.Equal("succeeded", run.GetProperty("status").GetString());
        Assert.Equal("Name the file login.txt", Assert.Single(await StepMessagesAsync(env)).GetProperty("text").GetString());
        var refused = await SendNowAsync(env, sessionId, "Too late", HttpStatusCode.Conflict);
        Assert.Equal("step_finished", refused.GetProperty("code").GetString());
    }
}
