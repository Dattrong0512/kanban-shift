using System.Text.Json;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Tests;

/// <summary>D5 automatic retry after a false auth_expired failure and read-only Jira OAuth permissions endpoint.</summary>
public sealed class WorkflowAuthRetryTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(45);

    [Fact]
    public async Task False_auth_expired_auto_retries_at_most_twice_when_cli_still_reports_signed_in()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        var authError = JsonElement.Parse(
            await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-code-2.1.346-auth-error.json")));
        WorkflowTests.Script(env.Claude, new
        {
            match = "Current step: Explain.",
            events = authError,
        });

        await WorkflowTests.StartAsync(env);

        var deadline = DateTime.UtcNow + WaitLimit;
        JsonElement wf = default;
        while (DateTime.UtcNow < deadline)
        {
            wf = await WorkflowTests.GetAsync(env);
            var steps = wf.GetProperty("steps").EnumerateArray().Count(s => s.GetProperty("step").GetString() == "explain");
            if (wf.GetProperty("substate").GetString() == "blocked" && steps >= 3)
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.Equal("explain", wf.GetProperty("column").GetString());
        Assert.Equal("blocked", wf.GetProperty("substate").GetString());
        Assert.Equal(WorkflowReasons.ProviderUnavailable, wf.GetProperty("reason").GetString());

        var explainRuns = wf.GetProperty("steps").EnumerateArray().Where(s => s.GetProperty("step").GetString() == "explain").ToList();
        Assert.Equal(3, explainRuns.Count);
    }

    [Fact]
    public async Task Confirmed_logged_out_auth_expired_stops_immediately_without_retrying()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        var authError = JsonElement.Parse(
            await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-code-2.1.346-auth-error.json")));
        WorkflowTests.Script(env.Claude, new
        {
            match = "Current step: Explain.",
            events = authError,
        });

        // After initial detection succeeded in SetupAsync, simulate the CLI genuinely losing its sign-in.
        env.Claude.SetState(new
        {
            loggedIn = false,
        });

        await WorkflowTests.StartAsync(env);
        var wf = await WorkflowTests.WaitAsync(env, "explain/blocked");
        Assert.Equal(WorkflowReasons.ProviderUnavailable, wf.GetProperty("reason").GetString());

        // Wait briefly to confirm no automatic retry starts.
        await Task.Delay(300);
        wf = await WorkflowTests.GetAsync(env);
        var explainRuns = wf.GetProperty("steps").EnumerateArray().Where(s => s.GetProperty("step").GetString() == "explain").ToList();
        Assert.Single(explainRuns);

        var providers = await env.Ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        var claude = providers.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == "claudeCode");
        Assert.Equal("loggedOut", claude.GetProperty("auth").GetProperty("state").GetString());
    }

    [Fact]
    public async Task Jira_permissions_endpoint_lists_only_read_only_oauth_scopes()
    {
        await using var env = await SessionsTests.SetupAsync();

        var permissions = await env.Ctx.JsonAsync(HttpMethod.Get, "/api/jira/permissions");
        Assert.True(permissions.GetProperty("readOnly").GetBoolean());
        var scopes = permissions.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()).ToList();
        Assert.NotEmpty(scopes);
        Assert.All(scopes, s =>
        {
            Assert.NotNull(s);
            Assert.DoesNotContain("write:", s!, StringComparison.Ordinal);
            Assert.DoesNotContain("delete:", s!, StringComparison.Ordinal);
        });
    }
}
