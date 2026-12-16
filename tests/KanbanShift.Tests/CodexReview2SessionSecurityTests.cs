using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions;

namespace KanbanShift.Tests;

/// <summary>Regression tests for Round 2 Batch B session, approval, shell policy, redaction, and process findings.</summary>
public sealed class CodexReview2SessionSecurityTests
{
    private const string Workspace = @"C:\ks\wt\p1\PROJ-1";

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
}
