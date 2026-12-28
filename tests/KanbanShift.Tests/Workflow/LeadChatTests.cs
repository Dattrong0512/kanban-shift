using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.TeamScript;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>D45: questions to the Lead of a ticket while its agents work. They only read, and reach nobody else.</summary>
public sealed class LeadChatTests
{
    /// <summary>Every brief of the side chat holds this line, so no other agent can take its answers.</summary>
    internal const string Brief = "KanbanShift side chat with the Lead.";

    internal static object Answer(string answer, object? proposal = null, int? times = null, string? waitFor = null, string? fail = null) => new
    {
        match = Brief,
        name = "side-chat",
        times,
        waitFor,
        fail,
        structured = new { answer, proposal },
    };

    internal static Task<JsonElement> ChatAsync(SessionsTests.Env env, int ticket = 0, HttpStatusCode expected = HttpStatusCode.OK) =>
        env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[ticket]}/lead-chat", expected: expected);

    internal static Task<JsonElement> AskAsync(SessionsTests.Env env, string text, string? requestId = null, HttpStatusCode expected = HttpStatusCode.OK, int ticket = 0) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[ticket]}/lead-chat/messages", new { text, requestId }, expected);

    internal static async Task<JsonElement> UntilAsync(SessionsTests.Env env, Func<JsonElement, bool> done, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (true)
        {
            var chat = await ChatAsync(env);
            if (done(chat))
            {
                return chat;
            }

            Assert.True(DateTime.UtcNow < deadline, $"Never happened: {what}. Last: {chat.GetRawText()}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    internal static string? Text(JsonElement e, string name) => e.GetProperty(name).GetString();

    /// <summary>Waits until the newest message has this state.</summary>
    internal static async Task<JsonElement> MessageAsync(SessionsTests.Env env, string state) =>
        (await UntilAsync(env, c => c.GetProperty("messages").GetArrayLength() > 0 && Text(c.GetProperty("messages").EnumerateArray().Last(), "state") == state,
            "the message is " + state)).GetProperty("messages").EnumerateArray().Last();

    internal static async Task<List<JsonElement>> SessionsAsync(SessionsTests.Env env) =>
        [.. (await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/sessions")).EnumerateArray()];

    internal static async Task<T?> ScalarAsync<T>(SessionsTests.Env env, string sql, object? args = null)
    {
        await using var c = await env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>().OpenReadAsync();
        return await c.ExecuteScalarAsync<T>(sql, args);
    }

    /// <summary>A team of two workers that both wait for the test.</summary>
    internal static async Task<SessionsTests.Env> TwoWorkersAsync(params object[] answers)
    {
        var env = await SessionsTests.SetupAsync(NoLimits(), description: WithAc);
        Script(env.Claude,
        [
            .. answers,
            Split(Part(1, "one/"), Part(2, "two/")),
            Worker(1, "one/a.txt", "a", waitFor: "one"),
            Worker(2, "two/b.txt", "b", waitFor: "two"),
            Finish(),
        ]);
        await TeamScript.StartAsync(env, Team(Manual("claudeCode", "claudeCode")));
        await WaitForPhaseAsync(env, "workers", running: 2);
        await WaitForTurnsAsync(env, "worker-1", "worker-2");
        return env;
    }

    // ================================================================ LEAD-01

    [Fact]
    public async Task A_question_reaches_only_the_lead_while_two_workers_go_on()
    {
        await using var env = await TwoWorkersAsync(Answer("Both workers are still busy.", waitFor: "answer"));
        var before = await AgentsAsync(env);
        var sessionsBefore = (await SessionsAsync(env)).Select(s => Text(s, "id")).ToHashSet();

        var chat = await ChatAsync(env);
        Assert.Empty(chat.GetProperty("messages").EnumerateArray());
        Assert.Equal("claudeCode", Text(chat.GetProperty("lead"), "provider"));
        Assert.Equal(("implement", "running"), (Text(chat, "column"), Text(chat, "substate")));
        Assert.Equal([("Worker 1", "running"), ("Worker 2", "running")],
            chat.GetProperty("workers").EnumerateArray().Select(w => (Text(w, "label"), Text(w, "status"))));
        // Opening the chat starts nobody.
        Assert.Equal(sessionsBefore, (await SessionsAsync(env)).Select(s => Text(s, "id")).ToHashSet());

        await AskAsync(env, "How far are you?");
        await WaitForTurnsAsync(env, "side-chat");
        Assert.Equal("answering", Text(await MessageAsync(env, "answering"), "state"));

        var added = Assert.Single(await SessionsAsync(env), s => !sessionsBefore.Contains(Text(s, "id")));
        Assert.Equal(("ask", "reader", "readOnly"), (Text(added, "mode"), Text(added, "agentRole"), Text(added, "approvalMode")));
        env.Claude.Release("answer");
        var answered = await MessageAsync(env, "answered");
        Assert.Equal(("How far are you?", "Both workers are still busy."), (Text(answered, "text"), Text(answered, "answer")));
        Assert.Equal(JsonValueKind.Null, answered.GetProperty("proposalId").ValueKind);

        // Nobody else noticed: the same agents, in the same sessions, in the same attempt.
        Assert.Equal(before.Select(a => a.GetRawText()), (await AgentsAsync(env)).Select(a => a.GetRawText()));
        foreach (var worker in before.Where(a => Text(a, "role") == "worker"))
        {
            var detail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{Text(worker, "sessionId")}");
            Assert.DoesNotContain("How far are you?", detail.GetRawText(), StringComparison.Ordinal);
        }

        env.Claude.Release("one");
        env.Claude.Release("two");
        await WaitAsync(env, "testing/blocked");
        Assert.Equal(["Worker 1", "Worker 2"], (await AgentsAsync(env)).Where(a => Text(a, "role") == "worker").Select(a => Text(a, "label")).Order());
        Assert.Single(await StepRunsAsync(env));
        // The history stays with the ticket.
        Assert.Equal("Both workers are still busy.", Text(Assert.Single((await ChatAsync(env)).GetProperty("messages").EnumerateArray()), "answer"));
    }

    /// <summary>A ticket whose only step is done, and that waits for the user.</summary>
    internal static async Task<SessionsTests.Env> StandingStillAsync(int tickets = 1, params object[] answers)
    {
        var env = await SessionsTests.SetupAsync(description: WithAc, tickets: tickets);
        Script(env.Claude, [.. answers, Finish()]);
        await TeamScript.StartAsync(env, null);
        await WaitAsync(env, "testing/blocked");
        return env;
    }

    // ================================================================ LEAD-03

    [Fact]
    public async Task Questions_in_plan_implement_and_review_change_nothing_and_reach_no_other_brief()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        await VerifyAsync(env, "login.txt");
        Script(env.Claude,
            Answer("It goes well."),
            new { match = "Current step: Plan.", structured = Plan, waitFor = "plan" },
            Finish(new Dictionary<string, string> { ["login.txt"] = "form" }, waitFor: "implement"),
            CodeReview(Approved, waitFor: "review"));
        await TeamScript.StartAsync(env, null, "plan");

        foreach (var step in new[] { "plan", "implement", "codeReview" })
        {
            var before = await WaitAsync(env, step + "/running");
            IReadOnlyList<JsonElement> runs;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while ((runs = await StepRunsAsync(env)).All(r => Text(r, "step") != step))
            {
                Assert.True(DateTime.UtcNow < deadline, "The step run never started: " + step);
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
            await AskAsync(env, $"How is the zebra-{step}?");
            Assert.Equal($"How is the zebra-{step}?", Text(await MessageAsync(env, "answered"), "text"));

            var after = await GetAsync(env);
            Assert.Equal(State(before), State(after));
            Assert.Equal(before.GetProperty("revision").GetInt32(), after.GetProperty("revision").GetInt32());
            Assert.Equal(before.GetProperty("plan").GetRawText(), after.GetProperty("plan").GetRawText());
            Assert.Equal(runs.Select(r => Text(r, "id")), (await StepRunsAsync(env)).Select(r => Text(r, "id")));
            env.Claude.Release(step == "codeReview" ? "review" : step);
        }

        await WaitAsync(env, "done/idle");
        Assert.Equal(3, (await ChatAsync(env)).GetProperty("messages").GetArrayLength());
        Assert.Equal(0, await ScalarAsync<int>(env, "SELECT COUNT(*) FROM step_runs WHERE COALESCE(brief, '') || COALESCE(note, '') LIKE '%zebra%'"));
        Assert.Equal(0, await ScalarAsync<int>(env,
            """
            SELECT COUNT(*) FROM session_messages m JOIN agent_sessions s ON s.id = m.session_id
            WHERE m.content LIKE '%zebra%' AND COALESCE(s.workflow_step, '') <> 'leadChat'
            """));
    }

    // ================================================================ questions that go wrong

    [Fact]
    public async Task A_question_is_asked_once_and_again_only_when_the_user_wants_it()
    {
        await using var env = await StandingStillAsync(1,
            new { match = Brief, name = "side-chat", times = 1, structured = new { nope = true } }, Answer("Now it works."));
        await AskAsync(env, "Is it done?", "request-1");
        var failed = await MessageAsync(env, "failed");
        Assert.Contains("right shape", Text(failed, "problem"), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("answer").ValueKind);

        // The client sends the same request again, because it never got the response.
        Assert.Single((await AskAsync(env, "Is it done?", "request-1")).GetProperty("messages").EnumerateArray());
        Assert.Single(env.Claude.Scripted("side-chat"));

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/lead-chat/messages/{Text(failed, "id")}/retry");
        Assert.Equal("Now it works.", Text(await MessageAsync(env, "answered"), "answer"));
        Assert.Equal(2, env.Claude.Scripted("side-chat").Count);
        await AskAsync(env, " ", expected: HttpStatusCode.BadRequest);
        Assert.Single(await StepRunsAsync(env));
    }

    [Fact]
    public async Task A_question_without_an_answer_waits_for_the_user_after_a_restart()
    {
        await using var env = await StandingStillAsync(1, Answer("Yes.", waitFor: "answer"));
        await AskAsync(env, "Is it done?");
        await WaitForTurnsAsync(env, "side-chat");

        var again = await env.RestartAsync();
        var message = Assert.Single((await ChatAsync(again)).GetProperty("messages").EnumerateArray());
        Assert.Equal(("interrupted", "Is it done?"), (Text(message, "state"), Text(message, "text")));
        again.Claude.Release("answer");
        await Task.Delay(1000, TestContext.Current.CancellationToken);
        Assert.Single(again.Claude.Scripted("side-chat"));

        await again.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{again.Tickets[0]}/lead-chat/messages/{Text(message, "id")}/retry");
        Assert.Equal("Yes.", Text(await MessageAsync(again, "answered"), "answer"));
    }

    [Fact]
    public async Task A_lead_conversation_that_the_cli_lost_is_replaced_once()
    {
        await using var env = await StandingStillAsync(1, Answer("From the facts."));
        env.Claude.SetState(new { loggedIn = true, conversations = "lost" });
        await AskAsync(env, "Is it done?");
        Assert.Equal("From the facts.", Text(await MessageAsync(env, "answered"), "answer"));
        Assert.Equal(2, (await SessionsAsync(env)).Count(s => Text(s, "workflowStep") == "leadChat"));
    }

    [Fact]
    public async Task A_personal_chat_never_gets_the_question()
    {
        await using var env = await StandingStillAsync(1, Answer("From the Lead."), new { match = "Hello", text = "Hi.", waitFor = "chat" });
        var chat = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", new { provider = "claudeCode", mode = "ask", text = "Hello" });
        await AskAsync(env, "Is it done?");
        // The chat keeps its place on the ticket. The question shows that it waits.
        await UntilAsync(env, c => Text(c.GetProperty("messages")[0], "problem") is not null, "the question says why it waits");
        Assert.Equal("waiting", Text(await MessageAsync(env, "waiting"), "state"));

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{Text(chat, "id")}/stop", new { });
        Assert.Equal("From the Lead.", Text(await MessageAsync(env, "answered"), "answer"));
        var detail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{Text(chat, "id")}");
        Assert.DoesNotContain("Is it done?", detail.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_ticket_that_has_not_started_has_no_lead_to_ask()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc, tickets: 2);
        Assert.Equal("not_started", Text(await AskAsync(env, "Hello?", expected: HttpStatusCode.Conflict), "code"));
        Assert.Empty((await ChatAsync(env)).GetProperty("messages").EnumerateArray());
        Assert.Empty(await SessionsAsync(env));
        await env.Ctx.JsonAsync(HttpMethod.Get, "/api/tickets/nope/lead-chat", expected: HttpStatusCode.NotFound);
    }
}
