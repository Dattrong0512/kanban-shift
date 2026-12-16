using System.Net;
using System.Text.Json;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

/// <summary>Regression tests for Round 2 Batch B session, approval, shell policy, redaction, and process findings.</summary>
public sealed class CodexReview2SessionSecurityTests
{
    private const string Workspace = @"C:\ks\wt\p1\PROJ-1";
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(45);

    private static string SessionStatusOf(JsonElement detail) => detail.GetProperty("session").GetProperty("status").GetString()!;

    private static IEnumerable<JsonElement> SessionEvents(JsonElement detail, string type) =>
        detail.GetProperty("events").EnumerateArray().Where(e => e.GetProperty("type").GetString() == type);

    private static IEnumerable<JsonElement> SessionMessages(JsonElement detail, string role) =>
        detail.GetProperty("messages").EnumerateArray().Where(m => m.GetProperty("role").GetString() == role);

    private static Task<JsonElement> StartSessionAsync(SessionsTests.Env env, string provider, string text, string mode = "write",
        string? approvalMode = null, int ticket = 0) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[ticket]}/sessions", new
        {
            provider,
            mode,
            approvalMode,
            text,
        });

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

    [Fact]
    public async Task R2_25_Undefined_approval_enum_integers_are_rejected_and_never_allow_or_persist_rules()
    {
        await using var env = await SessionsTests.SetupAsync();
        var id = (await StartSessionAsync(env, "claudeCode", "Deploy [approval:make deploy]", mode: "write"))
            .GetProperty("id").GetString()!;

        var detail = await WaitSessionAsync(env, id, d => SessionStatusOf(d) == "awaitingApproval", "awaitingApproval");
        var reqId = Assert.Single(SessionEvents(detail, "approvalRequested"))
            .GetProperty("data").GetProperty("requestId").GetString()!;

        // HTTP endpoint rejects integer enum values (allowIntegerValues: false).
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/approvals/{Uri.EscapeDataString(reqId)}", new
        {
            decision = 999,
            scope = 999,
        }, HttpStatusCode.BadRequest);

        // Direct facade calls also fail closed on undefined enum values.
        var sessions = env.Ctx.F.App.Services.GetRequiredService<ISessions>();
        var badDecision = await Assert.ThrowsAsync<SessionException>(() =>
            sessions.ResolveApprovalAsync(id, reqId, (ApprovalDecision)999, (ApprovalScope)999));
        Assert.Equal("invalid_decision", badDecision.Code);

        var badScope = await Assert.ThrowsAsync<SessionException>(() =>
            sessions.ResolveApprovalAsync(id, reqId, ApprovalDecision.Allow, (ApprovalScope)999));
        Assert.Equal("invalid_scope", badScope.Code);

        // No permission rule was persisted and the approval remains pending for legitimate resolution.
        var rules = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/permission-rules");
        Assert.Empty(rules.GetProperty("rules").EnumerateArray());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/approvals/{Uri.EscapeDataString(reqId)}", new
        {
            decision = "deny",
        });
        detail = await WaitSessionAsync(env, id, d => SessionStatusOf(d) == "idle" && SessionMessages(d, "assistant").Any(), "idle after deny");
        Assert.Contains(SessionMessages(detail, "assistant"), m => m.GetProperty("content").GetString()!.Contains("denied make deploy", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ls\ngit push")]
    [InlineData("ls\r\ngit push origin main")]
    [InlineData("git status\ngit commit -m x")]
    [InlineData("bash -lc \"ls\ngit push\"")]
    [InlineData("bash -lc 'ls'\ngit push")]
    [InlineData("echo ok && bash -lc \"ls\ngit push\"")]
    [InlineData("powershell -Command \"git status\ngit reset --hard HEAD~1\"")]
    public void R2_26_Multiline_and_nested_shell_commands_preserve_boundaries_and_are_denied_in_all_modes(string command)
    {
        foreach (var mode in new[] { ApprovalMode.ReadOnly, ApprovalMode.Ask, ApprovalMode.AutoEdits, ApprovalMode.FullAccess })
        {
            var decision = PermissionPolicy.EvaluateCommand(command, new PolicyContext(Workspace, [], [], mode));
            Assert.Equal(PolicyVerdict.Deny, decision.Verdict);
        }
    }

    [Fact]
    public void R2_26_Unwrap_preserves_multiline_separators_for_non_wrapper_commands()
    {
        Assert.Equal("ls\ngit push", ShellCommand.Unwrap("ls\ngit push"));
        Assert.Equal(["ls", "git push"], ShellCommand.Segments(ShellCommand.Unwrap("ls\ngit push")));
        Assert.Equal(["ls", "git push"], ShellCommand.Segments(ShellCommand.Unwrap("bash -lc \"ls\ngit push\"")));
    }

    [Theory]
    [InlineData("./ls")]
    [InlineData(".\\git.exe status")]
    [InlineData(@"C:\evil\ls.exe")]
    [InlineData("GIT_PAGER=calc git log")]
    [InlineData("git -c core.pager=calc status")]
    [InlineData("git --config-env=core.pager=P status")]
    [InlineData("git --exec-path=/tmp status")]
    [InlineData("git --git-dir=/tmp status")]
    [InlineData("git --work-tree=/tmp status")]
    [InlineData("git -C ../other status")]
    [InlineData("git grep -O calc foo")]
    [InlineData("rg --pre foo bar")]
    [InlineData("rg --pre=foo bar")]
    [InlineData("sed -i s/a/b/ file.txt")]
    [InlineData("sort -o out.txt in.txt")]
    [InlineData("sort --output=out.txt in.txt")]
    [InlineData("sort --compress-program=calc in.txt")]
    [InlineData("find . -fprintf out.txt %p")]
    [InlineData("find . -fls out.txt")]
    [InlineData("find . -fprint0 out.txt")]
    [InlineData("uniq in.txt out.txt")]
    [InlineData("Where-Object { Remove-Item x }")]
    public void R2_27_Path_qualified_executables_and_mutating_flags_are_never_auto_allowed_as_read_only(string command)
    {
        var ask = PermissionPolicy.EvaluateCommand(command, new PolicyContext(Workspace, [], [], ApprovalMode.Ask));
        Assert.NotEqual(PolicyVerdict.Allow, ask.Verdict);

        var readOnly = PermissionPolicy.EvaluateCommand(command, new PolicyContext(Workspace, [], [], ApprovalMode.ReadOnly));
        Assert.Equal(PolicyVerdict.Deny, readOnly.Verdict);
    }

    [Theory]
    [InlineData("git status")]
    [InlineData("git --no-pager diff --stat")]
    [InlineData("rg -n TODO src")]
    [InlineData("sort -u in.txt")]
    [InlineData("uniq -c in.txt")]
    public void R2_27_Safe_bare_read_only_commands_remain_allowed(string command)
    {
        var readOnly = PermissionPolicy.EvaluateCommand(command, new PolicyContext(Workspace, [], [], ApprovalMode.ReadOnly));
        Assert.Equal(PolicyVerdict.Allow, readOnly.Verdict);
    }
}
