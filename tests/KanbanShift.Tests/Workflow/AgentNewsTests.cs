using System.Text.Json;
using KanbanShift.Infrastructure.Hosting;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>"Agents feed" and "Needs you".</summary>
public sealed class AgentNewsTests
{
    private static async Task<List<JsonElement>> NeedsAsync(SessionsTests.Env env) =>
        [.. (await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/agents/needs-you")).GetProperty("items").EnumerateArray()];

    private static async Task<(List<JsonElement> Items, string? Next)> FeedAsync(SessionsTests.Env env, string query = "")
    {
        var feed = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/agents/feed{query}");
        return ([.. feed.GetProperty("items").EnumerateArray()], feed.GetProperty("next").GetString());
    }

    private static string Line(JsonElement item) => $"{item.GetProperty("kind").GetString()}: {item.GetProperty("text").GetString()}";

    [Fact]
    public async Task The_feed_tells_each_step_once_and_needs_you_lists_what_waits()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, new
        {
            match = "Current step: Implement.",
            waitFor = "go",
            structured = new { summary = "Done.", filesChanged = new[] { "a.txt" } },
            writeFiles = new Dictionary<string, string> { ["a.txt"] = "a\n" },
        });
        Assert.Empty(await NeedsAsync(env));

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/start", new
        {
            workspaceMode = "worktree",
            reuseExisting = false,
            codeProvider = "claudeCode",
            targetColumn = "implement",
            skip = true,
        });
        await WaitAsync(env, "implement/running");
        var ticket = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}");
        var key = ticket.GetProperty("issueKey").GetString();
        var stop = env.Ctx.F.App.Services.GetRequiredService<AppStop>();
        Assert.Equal([$"{key}: Implement"], await stop.BusyAsync(TestContext.Current.CancellationToken));

        env.Claude.Release("go");
        await WaitAsync(env, "testing/blocked");
        Assert.Empty(await stop.BusyAsync(TestContext.Current.CancellationToken));

        var need = Assert.Single(await NeedsAsync(env));
        Assert.Equal((key, "failed: There is no approved test command."), (need.GetProperty("ticketKey").GetString(), Line(need)));

        var (items, next) = await FeedAsync(env);
        Assert.Null(next);
        Assert.Equal("test: There is no approved test command.", Line(items[0]));
        var started = Assert.Single(items, i => Line(i) == "started: Implement started.");
        Assert.Equal(("claudeCode", "Claude"), (started.GetProperty("agent").GetProperty("kind").GetString(), started.GetProperty("agent").GetProperty("name").GetString()));
        Assert.Equal(items.Count, items.Select(i => i.GetProperty("id").GetString()).Distinct().Count());

        // Pages neither repeat nor lose an item, also when several have the same time.
        var read = new List<string>();
        string? before = null;
        do
        {
            var (page, following) = await FeedAsync(env, $"?limit=1{(before is null ? "" : $"&before={before}")}");
            read.AddRange(page.Select(i => i.GetProperty("id").GetString()!));
            before = following;
        }
        while (before is not null);
        Assert.Equal(items.Select(i => i.GetProperty("id").GetString()!), read);
    }

    [Fact]
    public async Task An_answer_in_the_chat_is_news_and_a_question_for_permission_needs_the_user()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, new { match = "Say hi", text = "## Hello\nMore." });
        var chat = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", new
        {
            provider = "claudeCode",
            mode = "write",
            text = "Say hi",
        });
        var url = $"/api/sessions/{chat.GetProperty("id").GetString()}";
        await UntilAsync(async () => (await FeedAsync(env)).Items.Exists(i => Line(i) == "message: Hello"));

        await env.Ctx.JsonAsync(HttpMethod.Post, $"{url}/messages", new { text = "Run it [approval:make deploy]" });
        await UntilAsync(async () => (await NeedsAsync(env)).Count == 1);
        Assert.Equal("approval: Allow this? make deploy", Line((await NeedsAsync(env))[0]));
    }

    private static async Task UntilAsync(Func<Task<bool>> done)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!await done())
        {
            Assert.True(DateTime.UtcNow < deadline, "It never happened.");
            await Task.Delay(50);
        }
    }
}
