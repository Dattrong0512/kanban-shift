using System.Text.Json;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

/// <summary>D5 automatic retry after a false auth_expired failure and read-only Jira OAuth permissions endpoint.</summary>
public sealed class WorkflowAuthRetryTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(45);

    [Fact]
    public async Task False_auth_expired_auto_retries_at_most_once_when_cli_still_reports_signed_in()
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
            if (wf.GetProperty("substate").GetString() == "blocked" && steps >= 2)
            {
                break;
            }

            await Task.Delay(100);
        }

        // Wait briefly to ensure no 3rd automatic attempt is spawned.
        await Task.Delay(300);
        wf = await WorkflowTests.GetAsync(env);

        Assert.Equal("explain", wf.GetProperty("column").GetString());
        Assert.Equal("blocked", wf.GetProperty("substate").GetString());
        Assert.Equal(WorkflowReasons.AuthExpired, wf.GetProperty("reason").GetString());

        var explainRuns = wf.GetProperty("steps").EnumerateArray().Where(s => s.GetProperty("step").GetString() == "explain").ToList();
        Assert.Equal(2, explainRuns.Count);
    }

    [Fact]
    public async Task Start_with_open_terminal_moves_ticket_without_headless_session_and_allows_reusing_current_branch()
    {
        await using var env = await SessionsTests.SetupAsync(tickets: 2, description: WorkflowTests.WithAc);
        env.Repo.Write("README.md", "dirty local change on main");

        var previewCustom = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/start/preview", new
        {
            workspaceMode = "worktree",
            reuseExisting = false,
            branchName = "DSDR-2210-Custom-Name",
        });
        Assert.Equal("DSDR-2210-Custom-Name", previewCustom.GetProperty("branch").GetString());
        Assert.Empty(previewCustom.GetProperty("problems").EnumerateArray());

        // Ticket 0 starts in LocalBranch + ReuseExisting (dirty main) with OpenTerminal=true: no headless Explain session fires.
        var started0 = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/start", new
        {
            workspaceMode = "localBranch",
            reuseExisting = true,
            branchName = "main",
            codeProvider = "claudeCode",
            codeModel = "claude-opus-4-6",
            codeEffort = "high",
            reviewProvider = "codex",
            reviewModel = "gpt-6.2-sol",
            reviewEffort = "medium",
            openTerminal = true,
            targetColumn = "explain",
        });
        Assert.Equal("explain", started0.GetProperty("column").GetString());
        Assert.Equal("idle", started0.GetProperty("substate").GetString());
        Assert.Equal("main", started0.GetProperty("branch").GetString());
        Assert.Empty(started0.GetProperty("steps").EnumerateArray());

        await Task.Delay(250);
        var sessions0 = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/sessions");
        Assert.Empty(sessions0.EnumerateArray());

        // Ticket 1 can also reuse the same current branch (main) in LocalBranch mode without hitting local_branch_busy.
        var previewReuse = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[1]}/workflow/start/preview", new
        {
            workspaceMode = "localBranch",
            reuseExisting = true,
            branchName = "main",
        });
        Assert.Equal("main", previewReuse.GetProperty("branch").GetString());
        Assert.True(previewReuse.GetProperty("canReuse").GetBoolean());
        Assert.Empty(previewReuse.GetProperty("problems").EnumerateArray());

        // D16: openTerminal=true with targetColumn in Plan..CodeReview cannot bypass Explain.
        var bypassed = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[1]}/workflow/start", new
        {
            workspaceMode = "localBranch",
            reuseExisting = true,
            branchName = "main",
            codeProvider = "claudeCode",
            openTerminal = true,
            targetColumn = "implement",
        }, System.Net.HttpStatusCode.Conflict);
        Assert.Equal("explain_required", bypassed.GetProperty("code").GetString());

        var started1 = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[1]}/workflow/start", new
        {
            workspaceMode = "localBranch",
            reuseExisting = true,
            branchName = "main",
            codeProvider = "claudeCode",
            openTerminal = true,
            targetColumn = "explain",
        });
        Assert.Equal("explain", started1.GetProperty("column").GetString());
        Assert.Equal("idle", started1.GetProperty("substate").GetString());
        Assert.Equal("main", started1.GetProperty("branch").GetString());
        Assert.Empty(started1.GetProperty("steps").EnumerateArray());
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
        Assert.Equal(WorkflowReasons.AuthExpired, wf.GetProperty("reason").GetString());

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

    [Fact]
    public async Task Auth_expired_relogin_updates_detail_without_auto_run_and_retry_resumes_when_transcript_exists()
    {
        using var claudeRoot = new TempDir();
        await using var env = await SessionsTests.SetupAsync(
            description: WorkflowTests.WithAc,
            configure: services =>
            {
                services.AddSingleton(new WorkflowOptions
                {
                    ClaudeProjectsRoot = claudeRoot.Path,
                });
            });

        var authError = JsonElement.Parse(
            await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-code-2.1.346-auth-error.json")));
        WorkflowTests.Script(env.Claude, new
        {
            match = "Current step: Explain.",
            events = authError,
        });
        env.Claude.SetState(new
        {
            loggedIn = false,
        });

        await WorkflowTests.StartAsync(env);
        var blocked = await WorkflowTests.WaitAsync(env, "explain/blocked");
        Assert.Equal(WorkflowReasons.AuthExpired, blocked.GetProperty("reason").GetString());

        var firstSessions = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/sessions");
        var failedSession = Assert.Single(firstSessions.EnumerateArray());
        var originalSessionId = failedSession.GetProperty("id").GetString()!;
        var originalCliSessionId = failedSession.GetProperty("cliSessionId").GetString();
        Assert.Equal("failed", failedSession.GetProperty("status").GetString());
        Assert.Equal("auth_expired", failedSession.GetProperty("statusCode").GetString());
        Assert.False(string.IsNullOrWhiteSpace(originalCliSessionId));
        Assert.DoesNotContain("send a message", failedSession.GetProperty("statusDetail").GetString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Write the Claude transcript file on disk so B08 context-preserving retry can resume the failed session.
        var workspacePath = blocked.GetProperty("workspacePath").GetString()!;
        var slugDir = Path.Combine(claudeRoot.Path, SessionLogLocator.ClaudeWorkspaceSlug(workspacePath));
        Directory.CreateDirectory(slugDir);
        await File.WriteAllTextAsync(Path.Combine(slugDir, originalCliSessionId + ".jsonl"), "{\"type\":\"assistant\"}\n");

        // B07: re-authenticate and refresh provider -> detail updates without auto-running the step (Q4).
        env.Claude.SetState(new
        {
            loggedIn = true,
        });
        await env.Ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/refresh");

        var deadline = DateTime.UtcNow + WaitLimit;
        JsonElement updated = default;
        while (DateTime.UtcNow < deadline)
        {
            updated = await WorkflowTests.GetAsync(env);
            if (updated.GetProperty("detail").GetString() == "You're signed in again. Retry to continue this step.")
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.Equal("You're signed in again. Retry to continue this step.", updated.GetProperty("detail").GetString());
        Assert.True(updated.GetProperty("signInRestored").GetBoolean());
        var cards = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/workflows");
        Assert.True(Assert.Single(cards.EnumerateArray()).GetProperty("signInRestored").GetBoolean());
        Assert.Equal("blocked", updated.GetProperty("substate").GetString());
        Assert.Equal(WorkflowReasons.AuthExpired, updated.GetProperty("reason").GetString());

        await Task.Delay(300);
        updated = await WorkflowTests.GetAsync(env);
        Assert.Single(updated.GetProperty("steps").EnumerateArray());

        // B08: user clicks Retry -> reuses the same session and resumes the original CLI session ID.
        WorkflowTests.Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Resumed explain.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = WorkflowTests.Plan },
            new { match = "Current step: PlanReview.", structured = WorkflowTests.Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Current step: Implement.", structured = new { summary = "Implemented.", filesChanged = new[] { "a.txt" } } });

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/retry");
        await WorkflowTests.MoveToPlanAfterExplainAsync(env);
        var progressed = await WorkflowTests.WaitAsync(env, "testing/blocked");
        var explainRuns = progressed.GetProperty("steps").EnumerateArray().Where(s => s.GetProperty("step").GetString() == "explain").ToList();
        Assert.Equal(2, explainRuns.Count);
        Assert.Equal(originalSessionId, explainRuns[0].GetProperty("sessionId").GetString());
        Assert.Equal(originalSessionId, explainRuns[1].GetProperty("sessionId").GetString());

        var claudeLogs = env.Claude.Log();
        Assert.Contains(claudeLogs, entry =>
        {
            var args = entry["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
            var idx = args.IndexOf("--resume");
            return idx >= 0 && idx + 1 < args.Count && args[idx + 1] == originalCliSessionId;
        });
    }

    [Fact]
    public async Task Auth_expired_retry_starts_fresh_session_when_transcript_is_missing()
    {
        using var claudeRoot = new TempDir();
        await using var env = await SessionsTests.SetupAsync(
            description: WorkflowTests.WithAc,
            configure: services =>
            {
                services.AddSingleton(new WorkflowOptions
                {
                    ClaudeProjectsRoot = claudeRoot.Path,
                });
            });

        var authError = JsonElement.Parse(
            await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-code-2.1.346-auth-error.json")));
        WorkflowTests.Script(env.Claude, new
        {
            match = "Current step: Explain.",
            events = authError,
        });
        env.Claude.SetState(new
        {
            loggedIn = false,
        });

        await WorkflowTests.StartAsync(env);
        await WorkflowTests.WaitAsync(env, "explain/blocked");
        var firstSessions = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/sessions");
        var originalSessionId = Assert.Single(firstSessions.EnumerateArray()).GetProperty("id").GetString()!;

        // Sign back in without creating any transcript file on disk.
        env.Claude.SetState(new
        {
            loggedIn = true,
        });
        await env.Ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/refresh");
        WorkflowTests.Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Fresh explain.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = WorkflowTests.Plan },
            new { match = "Current step: PlanReview.", structured = WorkflowTests.Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Current step: Implement.", structured = new { summary = "Implemented.", filesChanged = new[] { "a.txt" } } });

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/retry");
        await WorkflowTests.MoveToPlanAfterExplainAsync(env);
        var progressed = await WorkflowTests.WaitAsync(env, "testing/blocked");
        var explainRuns = progressed.GetProperty("steps").EnumerateArray().Where(s => s.GetProperty("step").GetString() == "explain").ToList();
        Assert.Equal(2, explainRuns.Count);
        var sessionIds = explainRuns.Select(r => r.GetProperty("sessionId").GetString()).ToList();
        Assert.Contains(originalSessionId, sessionIds);
        Assert.Equal(2, sessionIds.Distinct(StringComparer.Ordinal).Count());
    }
}
