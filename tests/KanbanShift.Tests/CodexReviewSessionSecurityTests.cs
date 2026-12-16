using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers.Agents;
using KanbanShift.Modules.Providers.Codex;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

/// <summary>Regression tests for Codex Round 1 Batch B findings (sessions, approval security, streaming redaction, process and credentials).</summary>
public sealed class CodexReviewSessionSecurityTests
{
    private const string Workspace = @"C:\ks\wt\p1\PROJ-1";
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(45);

    private static string SessionStatusOf(JsonElement detail) => detail.GetProperty("session").GetProperty("status").GetString()!;

    private static IEnumerable<JsonElement> SessionEvents(JsonElement detail, string type) =>
        detail.GetProperty("events").EnumerateArray().Where(e => e.GetProperty("type").GetString() == type);

    private static IEnumerable<JsonElement> SessionMessages(JsonElement detail, string role) =>
        detail.GetProperty("messages").EnumerateArray().Where(m => m.GetProperty("role").GetString() == role);

    private static async Task<JsonElement> WaitSessionAsync(SessionsTests.Env env, string sessionId, Func<JsonElement, bool> done, string what)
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

        throw new TimeoutException($"Timed out waiting for {what}. Last: {detail}");
    }

    // ================================================================ F-33

    [Theory]
    [InlineData(ApprovalMode.Ask, "git merge main")]
    [InlineData(ApprovalMode.AutoEdits, "git merge --no-ff feature")]
    [InlineData(ApprovalMode.FullAccess, "git merge origin/main")]
    [InlineData(ApprovalMode.ReadOnly, "git merge main")]
    [InlineData(ApprovalMode.Ask, "git rebase main")]
    [InlineData(ApprovalMode.AutoEdits, "git rebase -i HEAD~2")]
    [InlineData(ApprovalMode.FullAccess, "git rebase origin/main")]
    [InlineData(ApprovalMode.Ask, "git cherry-pick abc1234")]
    [InlineData(ApprovalMode.AutoEdits, "git cherry-pick --no-commit abc1234")]
    [InlineData(ApprovalMode.FullAccess, "git cherry-pick abc1234")]
    [InlineData(ApprovalMode.FullAccess, "git -C . merge main")]
    public void F33_permission_policy_denies_merge_rebase_and_cherry_pick_at_every_approval_mode(ApprovalMode mode, string command)
    {
        var allowAll = new PermissionRuleDto("r1", "p1", null, PermissionRuleKind.Command, PermissionPolicy.NormalizePattern(command),
            PermissionRuleDecision.Allow, "settings", 0);
        var context = new PolicyContext(Workspace, [command], [allowAll], mode);

        var decision = PermissionPolicy.EvaluateCommand(command, context);

        Assert.Equal(PolicyVerdict.Deny, decision.Verdict);
    }

    [Fact]
    public void F33_layer1_claude_and_codex_rules_block_merge_rebase_and_cherry_pick()
    {
        var profile = new ResolvedProfile(ProviderKind.ClaudeCode, @"C:\bin\claude.exe", "p1", ProfileAuthMode.Subscription, null, "sonnet", null);
        var spec = new AgentSessionSpec("s1", Workspace, AgentMode.Write, profile, "sonnet", null, null, null, null, null, ApprovalMode.FullAccess);
        var args = ClaudeCodeAgent.BuildArguments(spec, "cli-1", @"C:\tmp\mcp.json", @"C:\tmp\settings.json");
        var disallowed = args[args.IndexOf("--disallowedTools") + 1].Split(',');
        var settingsDeny = ClaudeCodeAgent.BuildSettings()["permissions"]!["deny"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();

        foreach (var cmd in new[] { "git merge", "git rebase", "git cherry-pick" })
        {
            Assert.Contains($"Bash({cmd})", disallowed);
            Assert.Contains($"Bash({cmd} *)", disallowed);
            Assert.Contains($"PowerShell({cmd})", disallowed);
            Assert.Contains($"PowerShell({cmd} *)", disallowed);
            Assert.Contains($"Bash({cmd} *)", settingsDeny);
        }

        Assert.Contains("[\"git\", [\"merge\", \"rebase\", \"cherry-pick\"]]", CodexRules.Content, StringComparison.Ordinal);
        Assert.Contains("decision = \"forbidden\"", CodexRules.Content, StringComparison.Ordinal);
    }

    // ================================================================ F-31

    [Fact]
    public async Task F31_failed_approval_downgrade_does_not_overwrite_db_or_dispatch_queued_turn_under_broader_mode()
    {
        await using var env = await SessionsTests.SetupAsync();
        env.Claude.SetState(new
        {
            loggedIn = true,
            rejectPermissionMode = true,
        });

        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", new
        {
            provider = "claudeCode",
            mode = "write",
            approvalMode = "fullAccess",
            confirmFullAccess = true,
            text = "[slow] Turn 1 running under Full access",
        });
        var sessionId = started.GetProperty("id").GetString()!;
        await WaitSessionAsync(env, sessionId, d => SessionStatusOf(d) == "running" && SessionEvents(d, "started").Any(), "turn 1 running");

        // Request downgrade to Ask every time and queue a second turn while turn 1 is still active.
        var patched = await env.Ctx.JsonAsync(HttpMethod.Patch, $"/api/sessions/{sessionId}/approval-mode", new
        {
            approvalMode = "ask",
        });
        Assert.Equal("fullAccess", patched.GetProperty("approvalMode").GetString());
        Assert.Equal("ask", patched.GetProperty("pendingApprovalMode").GetString());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{sessionId}/messages", new
        {
            text = "Queued turn that must NOT run under Full access [approval:make deploy]",
            delivery = "queue",
        });

        // After turn 1 ends, CLI rejects set_permission_mode -> session must hold back the queued turn and keep DB at fullAccess.
        var settled = await WaitSessionAsync(env, sessionId,
            d => SessionStatusOf(d) == "idle" && SessionEvents(d, "error").Any(),
            "idle after failed approval downgrade");

        Assert.Equal("fullAccess", settled.GetProperty("session").GetProperty("approvalMode").GetString());
        Assert.Equal("ask", settled.GetProperty("session").GetProperty("pendingApprovalMode").GetString());
        Assert.Equal("approval_mode_failed", settled.GetProperty("session").GetProperty("statusCode").GetString());

        // Turn 2 must still be queued and never answered.
        var userMessages = SessionMessages(settled, "user").ToList();
        Assert.Equal(2, userMessages.Count);
        Assert.Equal("queued", userMessages[1].GetProperty("status").GetString());
        Assert.Single(SessionMessages(settled, "assistant"));

        // Persisted SQLite approval_mode must still match the CLI's effective mode (fullAccess), not ask.
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        await using (var c = await db.OpenReadAsync())
        {
            var persisted = await c.ExecuteScalarAsync<string>("SELECT approval_mode FROM agent_sessions WHERE id = @id", new
            {
                id = sessionId,
            });
            Assert.Equal("fullAccess", persisted);
        }

        // Direct idle downgrade rejection must also return an error and keep persisted mode untouched.
        var rejected = await env.Ctx.JsonAsync(HttpMethod.Patch, $"/api/sessions/{sessionId}/approval-mode", new
        {
            approvalMode = "ask",
        }, HttpStatusCode.BadRequest);
        Assert.Equal("approval_mode_failed", rejected.GetProperty("code").GetString());

        await using (var c = await db.OpenReadAsync())
        {
            var persisted = await c.ExecuteScalarAsync<string>("SELECT approval_mode FROM agent_sessions WHERE id = @id", new
            {
                id = sessionId,
            });
            Assert.Equal("fullAccess", persisted);
        }

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{sessionId}/stop");
    }
}
