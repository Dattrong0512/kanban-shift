using System.Text;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Providers.Codex;

/// <summary>
/// D15 Layer 1 Starlark execpolicy rules written to <c>$CODEX_HOME\rules\kanbanshift.rules</c>.
/// Verified with <c>codex 0.175.0 execpolicy check</c>: <c>decision = "forbidden"</c> blocks direct
/// enabled built-in Git and credential commands even when <c>approvalPolicy = "never"</c>.
/// </summary>
internal static class CodexRules
{
    public const string FileName = "kanbanshift.rules";

    private static readonly Lock WriteLock = new();

    private static readonly (string RuleId, string Block)[] RuleBlocks =
    [
        (BuiltInPermissionRuleIds.DenyGitHistoryMutations, """
            prefix_rule(
                pattern = ["git", "push"],
                decision = "forbidden",
                justification = "KanbanShift D15: agents may never run git push. Push through KanbanShift UI.",
            )
            """),
        (BuiltInPermissionRuleIds.DenyGitHistoryMutations, """
            prefix_rule(
                pattern = ["git", "commit"],
                decision = "forbidden",
                justification = "KanbanShift D15: agents may never run git commit. Commit through KanbanShift UI.",
            )
            """),
        (BuiltInPermissionRuleIds.DenyGitHistoryMutations, """
            prefix_rule(
                pattern = ["git", ["merge", "rebase", "cherry-pick"]],
                decision = "forbidden",
                justification = "KanbanShift D15/D26: agents may never merge, rebase or cherry-pick branches.",
            )
            """),
        (BuiltInPermissionRuleIds.DenyGitHistoryMutations, """
            prefix_rule(
                pattern = ["git", "reset", "--hard"],
                decision = "forbidden",
                justification = "KanbanShift D15: agents may never run git reset --hard.",
            )
            """),
        (BuiltInPermissionRuleIds.DenyGitHistoryMutations, """
            prefix_rule(
                pattern = ["git", "clean"],
                decision = "forbidden",
                justification = "KanbanShift D15: agents may never run git clean.",
            )
            """),
        (BuiltInPermissionRuleIds.DenyGitBranchWorktree, """
            prefix_rule(
                pattern = ["git", "switch"],
                decision = "forbidden",
                justification = "KanbanShift D15: agents may never switch branches.",
            )
            """),
        (BuiltInPermissionRuleIds.DenyGitBranchWorktree, """
            prefix_rule(
                pattern = ["git", "checkout"],
                decision = "forbidden",
                justification = "KanbanShift D15: agents may never switch branches with git checkout.",
            )
            """),
        (BuiltInPermissionRuleIds.DenyGitBranchWorktree, """
            prefix_rule(
                pattern = ["git", "branch", ["-d", "-D", "--delete", "-m", "-M", "--move", "-f", "--force"]],
                decision = "forbidden",
                justification = "KanbanShift D15: agents may never delete, rename or force-move branches.",
            )
            """),
        (BuiltInPermissionRuleIds.DenyGitBranchWorktree, """
            prefix_rule(
                pattern = ["git", "worktree", ["remove", "prune", "move"]],
                decision = "forbidden",
                justification = "KanbanShift D15: agents may never remove, prune or move worktrees.",
            )
            """),
        (BuiltInPermissionRuleIds.DenyGitRefRewrite, """
            prefix_rule(
                pattern = ["git", "update-ref"],
                decision = "forbidden",
                justification = "KanbanShift D15: agents may never rewrite Git refs.",
            )
            """),
        (BuiltInPermissionRuleIds.DenyGitRefRewrite, """
            prefix_rule(
                pattern = ["git", ["filter-branch", "filter-repo"]],
                decision = "forbidden",
                justification = "KanbanShift D15: agents may never rewrite Git history.",
            )
            """),
        (BuiltInPermissionRuleIds.DenyCredentials, """
            prefix_rule(
                pattern = ["git", "credential"],
                decision = "forbidden",
                justification = "KanbanShift D15: agents may never access Git credentials.",
            )
            """),
        (BuiltInPermissionRuleIds.DenyCredentials, """
            prefix_rule(
                pattern = ["cmdkey"],
                decision = "forbidden",
                justification = "KanbanShift D15: agents may never access Windows Credential Manager.",
            )
            """),
        (BuiltInPermissionRuleIds.DenyCredentials, """
            prefix_rule(
                pattern = ["vaultcmd"],
                decision = "forbidden",
                justification = "KanbanShift D15: agents may never access Windows Credential Manager.",
            )
            """),
        (BuiltInPermissionRuleIds.DenyCredentials, """
            prefix_rule(
                pattern = ["security"],
                decision = "forbidden",
                justification = "KanbanShift D15: agents may never access the macOS Keychain.",
            )
            """),
    ];

    public static string Content => BuildContent(null);

    public static string BuildContent(IReadOnlySet<string>? disabledBuiltInRules)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Generated by KanbanShift — rewritten on every start. Do not edit.");
        sb.AppendLine("# D15 Layer 1 built-in Git and credential rules enforced even under Full access.");

        foreach (var (ruleId, block) in RuleBlocks)
        {
            if (!BuiltInPermissionRuleIds.IsEnabled(disabledBuiltInRules, ruleId))
            {
                continue;
            }

            sb.AppendLine();
            sb.AppendLine(block);
        }

        return sb.ToString();
    }

    public static string RulesPath(string codexHome) => Path.Combine(codexHome, "rules", FileName);

    public static string EnsureRulesFile(string codexHome, IReadOnlySet<string>? disabledBuiltInRules = null)
    {
        var content = BuildContent(disabledBuiltInRules);
        var rulesDir = Path.Combine(codexHome, "rules");
        var path = Path.Combine(rulesDir, FileName);

        lock (WriteLock)
        {
            Directory.CreateDirectory(rulesDir);

            if (!File.Exists(path) || File.ReadAllText(path) != content)
            {
                File.WriteAllText(path, content);
            }
        }

        return path;
    }
}
