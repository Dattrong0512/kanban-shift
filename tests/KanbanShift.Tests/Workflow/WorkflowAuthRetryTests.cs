using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

/// <summary>D5 automatic retry after a false auth_expired failure and read-only Jira OAuth permissions endpoint.</summary>
public sealed class WorkflowAuthRetryTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(45);

    /// <summary>
    /// <see cref="SessionsTests.SetupAsync"/> signs in both Claude and Codex by default; single-provider
    /// D5 auth-retry and crash tests sign Codex out so no cross-provider fallback masks the tested block path.
    /// </summary>
    private static async Task SignOutCodexAsync(SessionsTests.Env env)
    {
        env.Codex.SetState(new
        {
            loggedIn = false,
        });
        await env.Ctx.JsonAsync(HttpMethod.Post, "/api/providers/codex/refresh");
    }

    [Fact]
    public async Task False_auth_expired_auto_retries_at_most_once_when_cli_still_reports_signed_in()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        await SignOutCodexAsync(env);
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

        // Bug B: attempt 1 retried in-place without flashing Blocked; only attempt 2 transitioned to Blocked.
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        await using (var conn = await db.OpenReadAsync(TestContext.Current.CancellationToken))
        {
            var blockedTransitions = await conn.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM workflow_transitions WHERE ticket_id = @ticketId AND to_substate = 'blocked'",
                new
                {
                    ticketId = env.Tickets[0],
                });
            Assert.Equal(1, blockedTransitions);
        }

        // Bug A: lightweight CheckAuthAsync never spawns an extra heavy model discovery probe, and DB keeps expired.
        var modelProbes = env.Claude.Log().Count(e =>
        {
            var args = e["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
            return args.Contains("-p") && args.Contains("stream-json") && !args.Contains("--session-id") && !args.Contains("--resume");
        });
        Assert.Equal(1, modelProbes);

        var providers = await env.Ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        var claude = providers.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == "claudeCode");
        Assert.Equal("expired", claude.GetProperty("auth").GetProperty("state").GetString());
    }

    [Fact]
    public async Task Unrefreshable_oauth_expiry_does_not_auto_retry_or_overwrite_expired_state()
    {
        Assert.True(WorkflowEngine.IsUnrefreshableAuthError("OAuth session expired and could not be refreshed"));
        Assert.True(WorkflowEngine.IsUnrefreshableAuthError("API Error 401: invalid refresh_token, please log in again"));
        Assert.True(WorkflowEngine.IsUnrefreshableAuthError("Error: Not logged in"));
        Assert.False(WorkflowEngine.IsUnrefreshableAuthError("x"));
        Assert.False(WorkflowEngine.IsUnrefreshableAuthError("authentication_error"));

        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        await SignOutCodexAsync(env);

        // Claude reports an explicit unrefreshable OAuth expiry even though cached `claude auth status` still reports loggedIn: true.
        WorkflowTests.Script(env.Claude, new
        {
            match = "Current step: Explain.",
            events = new object[]
            {
                new
                {
                    type = "system",
                    subtype = "init",
                    session_id = "oauth-expired-1",
                    apiKeySource = "none",
                },
                new
                {
                    type = "result",
                    subtype = "success",
                    is_error = true,
                    error = "authentication_failed",
                    api_error_status = 401,
                    api_error_type = "authentication_error",
                    session_id = "oauth-expired-1",
                    result = "OAuth session expired and could not be refreshed. Please log in again.",
                },
            },
        });

        await WorkflowTests.StartAsync(env);
        var blocked = await WorkflowTests.WaitAsync(env, "explain/blocked");
        Assert.Equal(WorkflowReasons.AuthExpired, blocked.GetProperty("reason").GetString());

        await Task.Delay(300);
        var wf = await WorkflowTests.GetAsync(env);
        var explainRuns = wf.GetProperty("steps").EnumerateArray().Where(s => s.GetProperty("step").GetString() == "explain").ToList();
        Assert.Single(explainRuns);

        // Background/automatic auth checks (CheckAuthAsync & DetectOnStartupAsync) must NOT overwrite runtime
        // auth_state='expired' back to 'loggedIn' or flip signInRestored.
        var registry = env.Ctx.F.App.Services.GetRequiredService<IProviderRegistry>();
        var service = env.Ctx.F.App.Services.GetRequiredService<ProviderService>();
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        _ = await registry.CheckAuthAsync(ProviderKind.ClaudeCode, TestContext.Current.CancellationToken);
        await db.WriteAsync((c, tx) => c.ExecuteAsync(
            "UPDATE providers SET probe_schema_version = 0 WHERE kind = 'claudeCode'", transaction: tx), TestContext.Current.CancellationToken);
        await service.DetectOnStartupAsync(TestContext.Current.CancellationToken);

        var afterBackground = await env.Ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        var claudeAfterBackground = afterBackground.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == "claudeCode");
        Assert.Equal("expired", claudeAfterBackground.GetProperty("auth").GetProperty("state").GetString());

        await Task.Delay(250);
        wf = await WorkflowTests.GetAsync(env);
        Assert.False(wf.GetProperty("signInRestored").GetBoolean());
        Assert.NotEqual(WorkflowEngine.SignedInRetryDetail, wf.GetProperty("detail").GetString());

        // Explicit user-triggered refresh verifies live CLI auth and clears 'expired' -> 'loggedIn', surfacing
        // signInRestored without auto-running the blocked step.
        var refreshed = await env.Ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/refresh");
        Assert.Equal("loggedIn", refreshed.GetProperty("auth").GetProperty("state").GetString());

        var deadline = DateTime.UtcNow + WaitLimit;
        while (DateTime.UtcNow < deadline)
        {
            wf = await WorkflowTests.GetAsync(env);
            if (wf.GetProperty("signInRestored").GetBoolean())
            {
                break;
            }

            await Task.Delay(50);
        }

        Assert.True(wf.GetProperty("signInRestored").GetBoolean());
        Assert.Equal(WorkflowEngine.SignedInRetryDetail, wf.GetProperty("detail").GetString());
        Assert.Single(wf.GetProperty("steps").EnumerateArray(), s => s.GetProperty("step").GetString() == "explain");
    }

    private sealed class InterceptingProviderRegistry(ProviderService inner, Action onCheckAuth) : IProviderRegistry
    {
        public Task<IReadOnlyList<ProviderStatusDto>> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);

        public Task<ProviderStatusDto> RefreshAsync(ProviderKind kind, CancellationToken ct = default) => inner.RefreshAsync(kind, ct);

        public Task<ResolvedProfile> ResolveAsync(ProviderKind kind, string? profileId, CancellationToken ct = default) =>
            inner.ResolveAsync(kind, profileId, ct);

        public Task MarkAuthExpiredAsync(ProviderKind kind, string detail, CancellationToken ct = default) =>
            inner.MarkAuthExpiredAsync(kind, detail, ct);

        public Task MarkAuthConfirmedAsync(ProviderKind kind, CancellationToken ct = default) =>
            inner.MarkAuthConfirmedAsync(kind, ct);

        public async Task<ProviderStatusDto> CheckAuthAsync(ProviderKind kind, CancellationToken ct = default)
        {
            var result = await inner.CheckAuthAsync(kind, ct).ConfigureAwait(false);
            onCheckAuth();
            return result;
        }

        public Task ReportQuotaAsync(ProviderKind kind, ProviderQuotaDto quota, CancellationToken ct = default) =>
            inner.ReportQuotaAsync(kind, quota, ct);
    }

    [Fact]
    public async Task Transient_auth_flake_retries_in_place_without_flashing_blocked_and_clears_expired_on_success()
    {
        FakeAgent? claudeRef = null;
        var checkAuthCalls = 0;
        await using var env = await SessionsTests.SetupAsync(
            description: WorkflowTests.WithAc,
            configure: services =>
            {
                services.AddSingleton<IProviderRegistry>(sp => new InterceptingProviderRegistry(
                    sp.GetRequiredService<ProviderService>(),
                    () =>
                    {
                        if (Interlocked.Increment(ref checkAuthCalls) == 1 && claudeRef is not null)
                        {
                            // Deterministic handoff: attempt 1 failed transiently; attempt 2 will succeed.
                            WorkflowTests.Script(claudeRef, new
                            {
                                match = "Current step: Explain.",
                                structured = new
                                {
                                    summary = "Recovered cleanly after transient auth flake.",
                                    acceptanceCriteria = Array.Empty<string>(),
                                    questions = Array.Empty<string>(),
                                },
                            });
                        }
                    }));
            });
        claudeRef = env.Claude;

        var authError = JsonElement.Parse(
            await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-code-2.1.346-auth-error.json")));
        WorkflowTests.Script(env.Claude, new
        {
            match = "Current step: Explain.",
            events = authError,
        });

        await WorkflowTests.StartAsync(env);
        var settled = await WorkflowTests.WaitAsync(env, "explain/idle");
        Assert.Equal(1, Volatile.Read(ref checkAuthCalls));

        var explainRuns = settled.GetProperty("steps").EnumerateArray().Where(s => s.GetProperty("step").GetString() == "explain").ToList();
        Assert.Equal(2, explainRuns.Count);

        // Zero Blocked transitions were ever emitted for the transient auth flake.
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        await using (var conn = await db.OpenReadAsync(TestContext.Current.CancellationToken))
        {
            var blockedTransitions = await conn.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM workflow_transitions WHERE ticket_id = @ticketId AND to_substate = 'blocked'",
                new
                {
                    ticketId = env.Tickets[0],
                });
            Assert.Equal(0, blockedTransitions);
        }

        // Because the retry turn succeeded, MarkAuthConfirmedAsync cleared runtime auth_state='expired' back to 'loggedIn'.
        var providers = await env.Ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        var claude = providers.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == "claudeCode");
        Assert.Equal("loggedIn", claude.GetProperty("auth").GetProperty("state").GetString());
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
        await SignOutCodexAsync(env);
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
        await SignOutCodexAsync(env);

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
        await SignOutCodexAsync(env);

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

    [Fact]
    public async Task Crash_with_stderr_propagates_redacted_detail_through_session_changed_to_blocked_banner()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        await SignOutCodexAsync(env);
        WorkflowTests.Script(env.Claude, new
        {
            match = "Current step: Explain.",
            stderr = "\u001b[31mFailed to connect to MCP server: ECONNREFUSED\u001b[0m",
            exitCode = 1,
        });

        await WorkflowTests.StartAsync(env);
        var blocked = await WorkflowTests.WaitAsync(env, "explain/blocked");
        Assert.Equal(WorkflowReasons.ProviderUnavailable, blocked.GetProperty("reason").GetString());
        Assert.Contains("Failed to connect to MCP server: ECONNREFUSED", blocked.GetProperty("detail").GetString() ?? string.Empty, StringComparison.Ordinal);
    }
}
