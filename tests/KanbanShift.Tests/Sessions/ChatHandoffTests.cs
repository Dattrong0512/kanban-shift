using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using KanbanShift.Modules.Sessions;

namespace KanbanShift.Tests;

/// <summary>Changing the agent or the mode of a ticket's chat keeps the conversation going (D8, D18).</summary>
public sealed class ChatHandoffTests
{
    private static async Task<string> SendAsync(SessionsTests.Env env, string provider, string text, string mode = "ask", bool summary = true)
    {
        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", new
        {
            provider,
            mode,
            text,
            continueConversation = true,
            includeSummary = summary,
        });
        return started.GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> WaitForReplyAsync(SessionsTests.Env env, string sessionId)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        JsonElement detail = default;
        while (DateTime.UtcNow < deadline)
        {
            detail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{sessionId}");
            if (detail.GetProperty("session").GetProperty("status").GetString() == "idle"
                && detail.GetProperty("messages").EnumerateArray().Any(m => m.GetProperty("role").GetString() == "assistant"))
            {
                return detail;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Session {sessionId} never replied. Last: {detail.GetRawText()}");
    }

    private static string CliSession(JsonElement detail) => detail.GetProperty("session").GetProperty("cliSessionId").GetString()!;

    /// <summary>The brief of the latest Codex thread, as the fake received it.</summary>
    private static string CodexBrief(FakeAgent codex) => File.ReadAllLines(Path.Combine(codex.Dir, "fake-events.jsonl"))
        .Select(l => JsonNode.Parse(l)!.AsObject())
        .Last(e => e["event"]!.GetValue<string>().StartsWith("codex-thread/", StringComparison.Ordinal))["payload"]!["developerInstructions"]!.GetValue<string>();

    private static List<string> ClaudeArgs(FakeAgent claude) => [.. claude.Log()
        .Last(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "--append-system-prompt"))["args"]!.AsArray().Select(a => a!.GetValue<string>())];

    private static string Arg(List<string> args, string name) => args[args.IndexOf(name) + 1];

    [Fact]
    public async Task Switching_agent_hands_over_the_chat_and_switching_back_reopens_the_old_one()
    {
        await using var env = await SessionsTests.SetupAsync();
        var first = await WaitForReplyAsync(env, await SendAsync(env, "claudeCode", "Use the blue banner"));

        // Claude is idle and waiting: Codex can take over at once and knows what was said.
        var second = await WaitForReplyAsync(env, await SendAsync(env, "codex", "Now add a close button"));
        Assert.Contains("User: Use the blue banner", CodexBrief(env.Codex), StringComparison.Ordinal);
        Assert.DoesNotContain("Now add a close button", CodexBrief(env.Codex), StringComparison.Ordinal);
        var ended = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{first.GetProperty("session").GetProperty("id").GetString()}");
        Assert.Equal(("completed", "replaced_by_new_chat"),
            (ended.GetProperty("session").GetProperty("status").GetString(), ended.GetProperty("session").GetProperty("statusCode").GetString()));

        // Back to Claude: its own conversation, plus only what it missed.
        var third = await WaitForReplyAsync(env, await SendAsync(env, "claudeCode", "Check the result"));
        Assert.NotEqual(first.GetProperty("session").GetProperty("id").GetString(), third.GetProperty("session").GetProperty("id").GetString());
        Assert.Equal(CliSession(first), CliSession(third));
        var args = ClaudeArgs(env.Claude);
        Assert.Equal(CliSession(first), Arg(args, "--resume"));
        var brief = Arg(args, "--append-system-prompt");
        Assert.Contains("User: Now add a close button", brief, StringComparison.Ordinal);
        Assert.Contains("Codex: ", brief, StringComparison.Ordinal);
        Assert.DoesNotContain("Use the blue banner", brief, StringComparison.Ordinal);
        Assert.NotEqual(CliSession(first), CliSession(second));
    }

    [Fact]
    public async Task Changing_the_mode_keeps_the_same_conversation_without_a_summary()
    {
        await using var env = await SessionsTests.SetupAsync();
        var ask = await WaitForReplyAsync(env, await SendAsync(env, "claudeCode", "Where is the login form?"));
        var write = await WaitForReplyAsync(env, await SendAsync(env, "claudeCode", "Fix it", mode: "write"));
        Assert.Equal(CliSession(ask), CliSession(write));
        Assert.DoesNotContain("earlier-conversation", Arg(ClaudeArgs(env.Claude), "--append-system-prompt"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Summary_is_left_out_when_the_user_declines_it()
    {
        await using var env = await SessionsTests.SetupAsync();
        await WaitForReplyAsync(env, await SendAsync(env, "claudeCode", "Private note for Claude"));
        await WaitForReplyAsync(env, await SendAsync(env, "codex", "Start over", summary: false));
        Assert.DoesNotContain("Private note for Claude", CodexBrief(env.Codex), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("claudeCode", "codex")]
    [InlineData("codex", "claudeCode")]
    public async Task Lost_conversation_restarts_with_a_full_summary_and_answers_the_message_once(string provider, string other)
    {
        await using var env = await SessionsTests.SetupAsync();
        var first = await WaitForReplyAsync(env, await SendAsync(env, provider, "Remember the blue banner"));
        await WaitForReplyAsync(env, await SendAsync(env, other, "Something in between"));
        (provider == "codex" ? env.Codex : env.Claude).SetState(new
        {
            loggedIn = true,
            conversations = "lost",
        });

        var restarted = await WaitForReplyAsync(env, await SendAsync(env, provider, "Which color was it?"));
        Assert.NotEqual(CliSession(first), CliSession(restarted));
        Assert.Single(restarted.GetProperty("messages").EnumerateArray(), m => m.GetProperty("role").GetString() == "user");
        var notice = Assert.Single(restarted.GetProperty("events").EnumerateArray(), e => e.GetProperty("type").GetString() == "notice");
        Assert.Equal("conversation_restarted", notice.GetProperty("data").GetProperty("code").GetString());
        var brief = provider == "codex" ? CodexBrief(env.Codex) : Arg(ClaudeArgs(env.Claude), "--append-system-prompt");
        Assert.Contains("User: Remember the blue banner", brief, StringComparison.Ordinal);
        Assert.Contains("User: Something in between", brief, StringComparison.Ordinal);
        Assert.DoesNotContain("Which color was it?", brief, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Switching_away_from_a_running_agent_ends_it_as_a_handover()
    {
        await using var env = await SessionsTests.SetupAsync();
        var id = await SendAsync(env, "claudeCode", "[slow] Long answer");
        var busy = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", new
        {
            provider = "codex",
            mode = "ask",
            text = "Hello",
            continueConversation = true,
        }, HttpStatusCode.Conflict);
        Assert.Equal("The agent is still working on this ticket. Wait for it to finish or stop it first.", busy.GetProperty("error").GetString());

        var stopped = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/stop", new
        {
            reason = "switched_agent",
        });
        Assert.Equal(("completed", "switched_agent"), (stopped.GetProperty("status").GetString(), stopped.GetProperty("statusCode").GetString()));
        await WaitForReplyAsync(env, await SendAsync(env, "codex", "Take over"));
    }

    [Fact]
    public async Task Chat_during_a_workflow_step_names_the_step_that_is_running()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        WorkflowTests.Script(env.Claude, new
        {
            match = "Current step: Explain.",
            delayMs = 20_000,
            structured = new { summary = "Login", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() },
        });
        await WorkflowTests.StartAsync(env);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        var active = false;
        while (!active && DateTime.UtcNow < deadline)
        {
            var sessions = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/sessions");
            active = sessions.EnumerateArray().Any(s => s.GetProperty("status").GetString() == "running");
            await Task.Delay(50);
        }

        var busy = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", new
        {
            provider = "claudeCode",
            mode = "write",
            text = "Change the title.",
        }, HttpStatusCode.Conflict);
        Assert.Equal("ticket_busy", busy.GetProperty("code").GetString());
        Assert.StartsWith("Explain is running.", busy.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Long_chats_are_cut_to_the_newest_messages()
    {
        await using var env = await SessionsTests.SetupAsync();
        var id = await SendAsync(env, "claudeCode", "Oldest " + new string('a', 3000));
        await WaitForReplyAsync(env, id);
        for (var i = 0; i < 5; i++)
        {
            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/messages", new
            {
                text = $"Message {i} " + new string('b', 3000),
            });
        }

        await WaitForQueueAsync(env, id, 6);
        await WaitForReplyAsync(env, await SendAsync(env, "codex", "Continue"));
        var brief = CodexBrief(env.Codex);
        Assert.Contains("(Earlier messages are left out.)", brief, StringComparison.Ordinal);
        Assert.Contains("Message 4 ", brief, StringComparison.Ordinal);
        Assert.DoesNotContain("Oldest ", brief, StringComparison.Ordinal);
        Assert.InRange(brief.Length, 1000, ConversationHandoff.MaxSummaryLength + 2500);
    }

    private static async Task WaitForQueueAsync(SessionsTests.Env env, string id, int replies)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        while (DateTime.UtcNow < deadline)
        {
            var detail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{id}");
            if (detail.GetProperty("session").GetProperty("status").GetString() == "idle"
                && detail.GetProperty("messages").EnumerateArray().Count(m => m.GetProperty("role").GetString() == "assistant") >= replies)
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("The queued messages were not all answered.");
    }
}
