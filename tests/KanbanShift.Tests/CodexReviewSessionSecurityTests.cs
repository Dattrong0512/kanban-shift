using KanbanShift.Modules.Providers.Agents;
using KanbanShift.Modules.Providers.Codex;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Tests;

/// <summary>Regression tests for Codex Round 1 Batch B findings (sessions, approval security, streaming redaction, process and credentials).</summary>
public sealed class CodexReviewSessionSecurityTests
{
    private const string Workspace = @"C:\ks\wt\p1\PROJ-1";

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
}
