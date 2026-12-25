using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>The scripted fake CLIs with several agents at the same time.</summary>
public sealed class FakeAgentTests
{
    private static async Task<SessionDto> StartAsync(SessionsTests.Env env, ProviderKind provider, string text, string? group = "run-1", int ticket = 0) =>
        await env.Ctx.F.App.Services.GetRequiredService<ISessions>().StartAsync(new StartSessionRequest(env.Tickets[ticket], provider, AgentMode.Ask, text)
        {
            StepGroup = group,
            AgentLabel = group is null ? null : text,
            WorkflowStep = group is null ? null : "implement",
        });

    private static async Task<SessionDto> WaitAsync(SessionsTests.Env env, string sessionId, params SessionStatus[] until)
    {
        var sessions = env.Ctx.F.App.Services.GetRequiredService<ISessions>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        SessionDto? session = null;
        while (DateTime.UtcNow < deadline)
        {
            session = (await sessions.ListForTicketAsync(env.Tickets[0])).Single(s => s.Id == sessionId);
            if (until.Contains(session.Status))
            {
                return session;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Session {sessionId} is {session?.Status} {session?.StatusCode}.");
    }

    private static async Task<string?> TurnCodeAsync(SessionsTests.Env env, string sessionId)
    {
        var detail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{sessionId}");
        var turn = Assert.Single(detail.GetProperty("events").EnumerateArray(), e => e.GetProperty("type").GetString() == "turnCompleted");
        return turn.GetProperty("data").TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    [Fact]
    public async Task Parallel_agents_of_one_run_share_the_uses_of_a_response()
    {
        await using var env = await SessionsTests.SetupAsync(TeamScript.NoLimits());
        Script(env.Claude,
            new { match = "", times = 1, name = "first", waitFor = "go", fail = "error" },
            new { match = "", name = "later", waitFor = "go", text = "Done." });
        var started = await Task.WhenAll(Enumerable.Range(1, 4).Select(i => StartAsync(env, ProviderKind.ClaudeCode, "Worker " + i)));
        Assert.Equal(["Worker 1", "Worker 2", "Worker 3", "Worker 4"], started.Select(s => s.AgentLabel).Order());
        Assert.All(started, s => Assert.Equal("run-1", s.StepGroup));

        // All four work at the same time, and still nobody outside the group can start (D17).
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (env.Claude.Scripted("first").Count + env.Claude.Scripted("later").Count < 4 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.Equal((1, 3), (env.Claude.Scripted("first").Count, env.Claude.Scripted("later").Count));
        foreach (var group in new[] { null, "run-2" })
        {
            Assert.Equal("ticket_busy", (await Assert.ThrowsAsync<SessionException>(() => StartAsync(env, ProviderKind.Codex, "Other", group))).Code);
        }

        env.Claude.Release("go");
        await Task.WhenAll(started.Select(s => WaitAsync(env, s.Id, SessionStatus.Idle)));
        var codes = await Task.WhenAll(started.Select(s => TurnCodeAsync(env, s.Id)));
        Assert.Equal([null, null, null, "agent_error"], codes.Order());
    }

    [Theory]
    [InlineData(ProviderKind.ClaudeCode, "error", "agent_error")]
    [InlineData(ProviderKind.Codex, "error", "agent_error")]
    [InlineData(ProviderKind.ClaudeCode, "rateLimited", "rate_limited")]
    [InlineData(ProviderKind.Codex, "rateLimited", "rate_limited")]
    [InlineData(ProviderKind.ClaudeCode, "auth", "auth_expired")]
    [InlineData(ProviderKind.Codex, "auth", "auth_expired")]
    public async Task A_scripted_failure_is_reported_as_the_real_cli_reports_it(ProviderKind provider, string fail, string code)
    {
        await using var env = await SessionsTests.SetupAsync();
        var agent = provider == ProviderKind.Codex ? env.Codex : env.Claude;
        Script(agent, new { match = "", fail, writeFiles = new Dictionary<string, string> { ["partial.txt"] = "half" } });

        // A sign-in or usage problem stops the session; after another error the CLI waits for the next message.
        var session = await StartAsync(env, provider, "Work");
        await WaitAsync(env, session.Id, fail == "error" ? SessionStatus.Idle : SessionStatus.Failed);
        Assert.Equal(code, await TurnCodeAsync(env, session.Id));
        Assert.Equal(fail == "error", File.Exists(Path.Combine(env.Repo.Path, "partial.txt")));
    }
}
