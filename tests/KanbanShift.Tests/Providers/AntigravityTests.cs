using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Providers.Agents;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Providers.Gemini;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.IssueTrackingTests;

namespace KanbanShift.Tests;

/// <summary>Antigravity CLI (agy) as the program behind Gemini. The behaviour of the fake was checked against agy 1.6.4.</summary>
public sealed class AntigravityTests
{
    private static async Task<(Ctx Ctx, FakeAgent Agent, GitTestRepo Repo, string TicketId)> StartAsync()
    {
        var jira = await FakeAtlassianMcp.StartAsync();
        var host = await HostFixture.StartAsync(s => s.AddSingleton(new KanbanShift.Modules.IssueTracking.JiraOptions
        {
            Endpoint = jira.Endpoint,
            CallTimeout = TimeSpan.FromSeconds(20),
        }));
        var (cookie, csrf) = await host.LoginAsync();
        var ctx = new Ctx(host, jira, cookie, csrf);
        var repo = await GitTestRepo.CreateAsync();
        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
        {
            path = repo.Path,
        }, HttpStatusCode.Created);
        await ctx.ConnectAsync();
        ctx.Fake.AddIssue("AGY-1", "Antigravity ticket", "Do it.");
        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{project.GetProperty("id").GetString()}/tickets/import", new
        {
            issueKeys = new[] { "AGY-1" },
        });
        var agent = FakeAgent.Create(ProviderKind.GeminiCli);
        await ctx.JsonAsync(HttpMethod.Put, "/api/providers/additional/geminiCli/path", new
        {
            path = agent.AsAntigravity(),
        });
        return (ctx, agent, repo, imported[0].GetProperty("ticketId").GetString()!);
    }

    private static async Task<JsonElement> RunAsync(Ctx ctx, string ticketId, string mode, string text)
    {
        var started = await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/sessions", new
        {
            provider = "geminiCli",
            mode,
            text,
            model = "gemini-test",
            effort = "high",
        });
        var id = started.GetProperty("id").GetString();
        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (DateTime.UtcNow < deadline)
        {
            var detail = await ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{id}");
            if (detail.GetProperty("session").GetProperty("status").GetString() is "idle" or "failed")
            {
                return detail;
            }

            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException("The session did not finish.");
    }

    private static List<JsonNode> Events(FakeAgent agent, string name) =>
        [.. agent.Events().Where(e => e["event"]?.GetValue<string>() == name)];

    [Fact]
    public async Task A_refused_command_does_not_end_the_work()
    {
        var (ctx, agent, repo, ticketId) = await StartAsync();
        await using var closeHost = ctx;
        using var closeAgent = agent;
        using var closeRepo = repo;

        var detail = await RunAsync(ctx, ticketId, "write", "[approval:git push origin main]");

        Assert.Equal("idle", detail.GetProperty("session").GetProperty("status").GetString());
        Assert.Contains(detail.GetProperty("events").EnumerateArray(), e => e.GetProperty("type").GetString() == "policyDenied");
        var prompts = Events(agent, "session/prompt").Select(e => e.ToJsonString()).ToList();
        Assert.Equal(2, prompts.Count);
        Assert.Contains("That action was refused", prompts[1], StringComparison.Ordinal);
        Assert.Single(detail.GetProperty("events").EnumerateArray(), e => e.GetProperty("type").GetString() == "turnCompleted");

        var options = string.Concat(Events(agent, "session/set_config_option").Select(e => e.ToJsonString()));
        Assert.Contains("gemini-test", options, StringComparison.Ordinal);
        Assert.Contains("thought_level", options, StringComparison.Ordinal);
        var call = agent.Log().Last(e => e["args"] is JsonArray a && a.Count > 2 && a[0]!.GetValue<string>() == "acp");
        Assert.DoesNotContain("GEMINI_API_KEY", call["env"]!.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task It_does_not_start_in_a_repository_that_brings_its_own_hooks()
    {
        var (ctx, agent, repo, ticketId) = await StartAsync();
        await using var closeHost = ctx;
        using var closeAgent = agent;
        using var closeRepo = repo;
        repo.Write(".agents/hooks.json", "{}");

        var detail = await RunAsync(ctx, ticketId, "ask", "Hello");

        Assert.Equal("failed", detail.GetProperty("session").GetProperty("status").GetString());
        Assert.Contains("hooks.json", detail.GetProperty("session").GetProperty("statusDetail").GetString(), StringComparison.Ordinal);
        Assert.Empty(Events(agent, "session/new"));
    }

    [Fact]
    public void Read_only_rules_leave_nothing_to_run_or_write()
    {
        var read = Antigravity.BuildSettings(AgentMode.Review).ToJsonString();
        Assert.Contains("command(*)", read, StringComparison.Ordinal);
        Assert.Contains("\"deny\":[\"command(*)\",\"write_file(*)\"", read, StringComparison.Ordinal);

        var write = Antigravity.BuildSettings(AgentMode.Write);
        Assert.Equal(["command(*)", "write_file(*)"], write["permissions"]!["ask"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public void Models_are_grouped_by_family_with_their_efforts()
    {
        var (models, reason) = Antigravity.ParseModels(new CommandOutput(0,
            "Fetching available models...\ngemini-4-low\tGemini Four (Low)\ngemini-4-high\tGemini Four (High)\nplain\tPlain\n", "", false));

        Assert.Null(reason);
        Assert.Equal(["gemini-4", "plain"], models.Select(m => m.Id));
        Assert.Equal("Gemini Four", models[0].DisplayName);
        Assert.Equal(["low", "high"], models[0].Efforts!);
        Assert.Equal("high", models[0].DefaultEffort);
        Assert.Empty(models[1].Efforts!);
    }

    [Fact]
    public void Tool_calls_become_the_tools_that_the_policy_knows()
    {
        var command = GeminiCliAgent.MapAcpToolCall(JsonNode.Parse("""{"name":"run_command","kind":"execute","title":"x","rawInput":{"CommandLine":"git status"}}""") as JsonObject);
        Assert.Equal(("run_shell_command", "git status"), (command.ToolName, command.Input["command"]!.GetValue<string>()));

        var tool = GeminiCliAgent.MapAcpToolCall(JsonNode.Parse(
            """{"name":"call_mcp_tool","kind":"execute","rawInput":{"ServerName":"kanbanshift","ToolName":"qa_open","Arguments":{"path":"/"}}}""") as JsonObject);
        Assert.Equal("mcp__kanbanshift__qa_open", tool.ToolName);
        Assert.Equal("/", tool.Input["path"]!.GetValue<string>());

        Assert.Equal(@"C:\work\a.txt", Antigravity.NormalizePath("/C:/work/a.txt"));
    }
}
