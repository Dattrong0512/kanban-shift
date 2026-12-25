using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions;

internal enum PolicyVerdict
{
    Allow,
    Deny,
    Ask,
}

/// <summary>Outcome for one permission request; <see cref="Reason"/> is shown to the user and, on deny, sent to the agent.</summary>
internal sealed record PolicyDecision(PolicyVerdict Verdict, string Reason);

/// <summary>What the policy knows about the request's session.</summary>
internal sealed record PolicyContext(
    string Workspace,
    IReadOnlyCollection<string> ApprovedCommands,
    IReadOnlyList<PermissionRuleDto> Rules,
    ApprovalMode ApprovalMode = ApprovalMode.Ask,
    IReadOnlySet<string>? DisabledBuiltInRules = null);

/// <summary>
/// D15 permission policy, three tiers, evaluated by KanbanShift when the CLI asks for permission (Claude
/// <c>can_use_tool</c>, Codex <c>requestApproval</c>), never by prompt text:
/// 1. always denied, whatever the rules say (Git history/branch operations, credential folders, download-and-run);
/// 2. deny rules of the project/ticket;
/// 3. allowed automatically (reads, writes inside the ticket workspace, read-only shell commands, approved verification
///    commands, default build/test commands, allow rules); everything else asks the user.
/// Under Full access nothing asks: what cannot be checked against the deny rules is refused with a reason the agent can act on.
/// Pure: no I/O, so it is unit tested exhaustively.
/// </summary>
internal static partial class PermissionPolicy
{
    private static readonly HashSet<string> ShellTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "Bash", "PowerShell", "commandExecution", "shell", "run_shell_command",
    };

    private static readonly HashSet<string> WriteTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "Write", "Edit", "MultiEdit", "NotebookEdit", "write_file", "replace", "patch",
    };

    private static readonly HashSet<string> ReadTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "Read", "Grep", "Glob", "LS", "NotebookRead", "read_file", "grep_search", "list_directory", "list",
    };

    private static readonly HashSet<string> ReadOnlyPrograms = new(StringComparer.Ordinal)
    {
        "ls", "dir", "cat", "type", "head", "tail", "less", "more", "rg", "grep", "findstr", "find", "wc", "pwd", "echo",
        "tree", "which", "where", "file", "stat", "diff", "sort", "uniq", "cd", "get-childitem", "gci", "get-content",
        "gc", "select-string", "sls", "get-item", "get-location", "test-path", "resolve-path", "measure-object",
        "write-output", "write-host", "format-table", "select-object", "where-object", "sort-object",
    };

    private static readonly HashSet<string> ReadOnlyGit = new(StringComparer.Ordinal)
    {
        "status", "diff", "log", "show", "rev-parse", "ls-files", "blame", "describe", "grep", "shortlog", "reflog",
        "cat-file", "ls-tree", "merge-base", "name-rev",
    };

    /// <summary>Default build/test commands by stack (D15), matched as a prefix of the normalized command.</summary>
    private static readonly string[] BuildAndTest =
    [
        "dotnet build", "dotnet test", "dotnet restore", "dotnet format",
        "npm test", "npm run test", "npm run build", "npm run lint", "npm run typecheck", "npm run check",
        "npx tsc", "npx vitest", "npx eslint", "npx prettier --check",
        "yarn test", "yarn build", "yarn lint", "pnpm test", "pnpm build", "pnpm lint", "pnpm run test", "pnpm run build",
        "cargo build", "cargo test", "cargo check", "cargo clippy", "cargo fmt",
        "go build", "go test", "go vet",
        "pytest", "python -m pytest", "py -m pytest", "python -m unittest",
        "mvn test", "mvn verify", "mvn compile", "gradle test", "gradle build", "./gradlew test", "./gradlew build",
        "gradlew test", "gradlew build",
    ];

    internal sealed record BuiltInRuleDefinition(
        string Id,
        string Tier,
        string Title,
        string Description,
        string? RiskWarning);

    /// <summary>Every built-in D15 rule enforced in structured runs (all enabled by default per project).</summary>
    public static readonly IReadOnlyList<BuiltInRuleDefinition> BuiltInCatalog =
    [
        new(
            BuiltInPermissionRuleIds.DenyGitHistoryMutations,
            "deny",
            "Block Git commit, push, merge, rebase, and destructive reset/clean",
            "git push, git commit, git merge, git rebase, git cherry-pick, git reset --hard, git clean",
            "Disabling this rule lets structured agents run git commit, git push, git merge, git rebase, git cherry-pick, git reset --hard, and git clean (subject to your approval mode and custom rules). Agents could push unfinished code or discard uncommitted work without using the Changes view."),
        new(
            BuiltInPermissionRuleIds.DenyGitBranchWorktree,
            "deny",
            "Block branch switching, deletion, renaming, and worktree removal",
            "switching branches (git checkout <branch>, git switch), deleting or renaming branches, removing worktrees",
            "Disabling this rule lets structured agents switch, delete, or rename branches and remove Git worktrees. Switching branches mid-run can write ticket edits onto the wrong branch."),
        new(
            BuiltInPermissionRuleIds.DenyGitRefRewrite,
            "deny",
            "Block rewriting Git refs and repository history",
            "rewriting refs or history (git update-ref, filter-branch)",
            "Disabling this rule lets structured agents rewrite Git references and history using git update-ref, git filter-branch, or git filter-repo, which can permanently corrupt commit history."),
        new(
            BuiltInPermissionRuleIds.DenyCredentials,
            "deny",
            "Block access to credential folders, files, and stores",
            "credential folders and stores (.ssh, .aws, .azure, .git-credentials, .npmrc, Credential Manager)",
            "Disabling this rule lets structured agents read or write sensitive credential locations (.ssh, .aws, .azure, .npmrc, .git-credentials, provider auth files) and run credential tools (cmdkey, vaultcmd, security, git credential), risking credential exposure."),
        new(
            BuiltInPermissionRuleIds.DenyDownloadAndRun,
            "deny",
            "Block downloading and piping remote scripts to a shell",
            "downloading and running a script (curl … | sh, iwr … | iex)",
            "Disabling this rule allows structured agents to pipe downloaded remote scripts directly into a shell (such as curl | sh or iwr | iex), which can execute unreviewed remote code."),
        new(
            BuiltInPermissionRuleIds.DenyWorkspaceBoundary,
            "deny",
            "Block writes outside the ticket workspace or into .git",
            "writing outside the ticket workspace or into .git",
            "Disabling this rule lets structured agents write files outside the ticket workspace or directly edit repository .git metadata and hooks (subject to provider sandboxes and your approval mode)."),
        new(
            BuiltInPermissionRuleIds.AllowWorkspaceReads,
            "allow",
            "Auto-allow reading files inside the ticket workspace",
            "reading files inside the ticket workspace (edits depend on the project's approval level)",
            null),
        new(
            BuiltInPermissionRuleIds.AllowReadOnlyCommands,
            "allow",
            "Auto-allow read-only shell commands",
            "read-only commands (ls, cat, rg, git status/diff/log/show, Get-ChildItem …)",
            null),
        new(
            BuiltInPermissionRuleIds.AllowApprovedVerification,
            "allow",
            "Auto-allow approved project verification commands",
            "approved verification commands of this project",
            null),
        new(
            BuiltInPermissionRuleIds.AllowDefaultBuildTest,
            "allow",
            "Auto-allow default build and test commands",
            "default build and test commands (dotnet build/test, npm test, npm run build/lint, cargo, go, pytest, mvn, gradle)",
            null),
        new(
            BuiltInPermissionRuleIds.AllowKanbanShiftMcp,
            "allow",
            "Auto-allow KanbanShift read-only MCP tools",
            "KanbanShift's read-only MCP tools",
            null),
    ];

    public static BuiltInRuleDefinition? FindBuiltInRule(string? ruleId) =>
        string.IsNullOrWhiteSpace(ruleId)
            ? null
            : BuiltInCatalog.FirstOrDefault(r => string.Equals(r.Id, ruleId, StringComparison.Ordinal));

    public static BuiltInPermissionTiersDto BuiltInSummaryFor(IReadOnlySet<string>? disabledRuleIds)
    {
        var rules = BuiltInCatalog
            .Select(r => new BuiltInPermissionRuleDto(
                r.Id,
                r.Tier,
                r.Title,
                r.Description,
                r.RiskWarning,
                BuiltInPermissionRuleIds.IsEnabled(disabledRuleIds, r.Id)))
            .ToList();
        var denied = rules.Where(r => r.Tier == "deny" && r.Enabled).Select(r => r.Description).ToList();
        var allowed = rules.Where(r => r.Tier == "allow" && r.Enabled).Select(r => r.Description).ToList();
        return new BuiltInPermissionTiersDto(denied, allowed)
        {
            Rules = rules,
        };
    }

    /// <summary>The default built-in tiers in words (all enabled), for the settings screen and agent-config preview.</summary>
    public static readonly BuiltInPermissionTiersDto BuiltInSummary = BuiltInSummaryFor(null);

    private static bool IsBuiltInEnabled(PolicyContext context, string ruleId) =>
        BuiltInPermissionRuleIds.IsEnabled(context.DisabledBuiltInRules, ruleId);

    public static PolicyDecision Evaluate(string? toolName, JsonNode? input, PolicyContext context)
    {
        var tool = toolName ?? string.Empty;

        if (IsKanbanShiftMcpTool(tool) && IsBuiltInEnabled(context, BuiltInPermissionRuleIds.AllowKanbanShiftMcp))
        {
            return new PolicyDecision(PolicyVerdict.Allow, "KanbanShift's read-only MCP tools are always allowed.");
        }

        if (ShellTools.Contains(tool))
        {
            var command = ShellCommand.FromInput(input?["command"]);
            if (command is null)
            {
                return context.ApprovalMode switch
                {
                    ApprovalMode.ReadOnly => new PolicyDecision(PolicyVerdict.Deny, "Read-only sessions may not run unreadable commands."),
                    ApprovalMode.FullAccess => new PolicyDecision(PolicyVerdict.Deny, "The command could not be read. Send it as a plain command line."),
                    _ => new PolicyDecision(PolicyVerdict.Ask, "The command could not be read."),
                };
            }

            return EvaluateCommand(command, context);
        }

        if (WriteTools.Contains(tool) || string.Equals(tool, "fileChange", StringComparison.OrdinalIgnoreCase))
        {
            return EvaluateWrite(tool, input, context);
        }

        if (ReadTools.Contains(tool))
        {
            var path = Str(input?["file_path"]) ?? Str(input?["filePath"]) ?? Str(input?["notebook_path"]) ?? Str(input?["path"]);

            if (path is not null && IsBuiltInEnabled(context, BuiltInPermissionRuleIds.DenyCredentials) && IsCredentialPath(path))
            {
                return new PolicyDecision(PolicyVerdict.Deny, "Agents may not read credential folders or files.");
            }

            if (path is null || IsInside(path, context.Workspace))
            {
                if (IsBuiltInEnabled(context, BuiltInPermissionRuleIds.AllowWorkspaceReads))
                {
                    return new PolicyDecision(PolicyVerdict.Allow, "Reading inside the ticket workspace is allowed.");
                }

                if (context.ApprovalMode == ApprovalMode.FullAccess)
                {
                    return ToolRules(tool, context) ?? new PolicyDecision(PolicyVerdict.Allow, "Allowed under Full access.");
                }

                if (context.ApprovalMode == ApprovalMode.ReadOnly)
                {
                    return ToolRules(tool, context) ?? new PolicyDecision(PolicyVerdict.Deny, "Automatic workspace reads are disabled for this project.");
                }

                return ToolRules(tool, context) ?? new PolicyDecision(PolicyVerdict.Ask, "Reading files inside the ticket workspace needs your approval.");
            }

            if (context.ApprovalMode == ApprovalMode.ReadOnly)
            {
                return new PolicyDecision(PolicyVerdict.Deny, "Read-only sessions may not read outside the ticket workspace.");
            }

            return ToolRules(tool, context) ?? (context.ApprovalMode == ApprovalMode.FullAccess
                ? new PolicyDecision(PolicyVerdict.Allow, "Allowed under Full access.")
                : new PolicyDecision(PolicyVerdict.Ask, "Reading outside the ticket workspace needs your approval."));
        }

        if (context.ApprovalMode == ApprovalMode.ReadOnly)
        {
            return new PolicyDecision(PolicyVerdict.Deny, $"Read-only sessions may not use {tool}.");
        }

        var toolDecision = ToolRules(tool, context);
        if (toolDecision is not null)
        {
            return toolDecision;
        }

        return context.ApprovalMode == ApprovalMode.FullAccess
            ? new PolicyDecision(PolicyVerdict.Allow, "Allowed under Full access.")
            : new PolicyDecision(PolicyVerdict.Ask, $"{tool} needs your approval.");
    }

    public static PolicyDecision EvaluateCommand(string commandLine, PolicyContext context)
    {
        var whole = ShellCommand.Unwrap(commandLine);
        var forbidden = Forbidden(whole, context.Workspace, context.DisabledBuiltInRules);
        if (forbidden is not null)
        {
            return new PolicyDecision(PolicyVerdict.Deny, forbidden);
        }

        var rawSegments = ShellCommand.Segments(whole);
        if (ShellCommand.HasUnclosedQuote(whole) || rawSegments.Any(ShellCommand.HasUnclosedQuote))
        {
            if (context.ApprovalMode == ApprovalMode.ReadOnly)
            {
                return new PolicyDecision(PolicyVerdict.Deny, "Read-only sessions may not run commands with unclosed quotes.");
            }

            if (context.ApprovalMode != ApprovalMode.FullAccess)
            {
                return new PolicyDecision(PolicyVerdict.Ask, "The command has unclosed quotes and needs your approval.");
            }

            // The quotes cannot be trusted to hide text (an apostrophe in a here-string leaves one open): check every word as if there were none.
            whole = whole.Replace('"', ' ').Replace('\'', ' ');
            if (Forbidden(whole, context.Workspace, context.DisabledBuiltInRules) is { } hidden)
            {
                return new PolicyDecision(PolicyVerdict.Deny, hidden);
            }

            rawSegments = ShellCommand.Segments(whole);
        }

        var pairs = rawSegments
            .Select(raw => (Raw: raw, Normalized: ShellCommand.Normalize(raw)))
            .Where(p => p.Normalized.Length > 0)
            .ToList();
        var segments = pairs.Select(p => p.Normalized).ToList();
        foreach (var segment in segments)
        {
            if (MatchRule(segment, PermissionRuleKind.Command, PermissionRuleDecision.Deny, context) is { } rule)
            {
                return new PolicyDecision(PolicyVerdict.Deny, $"Denied by a {Scope(rule)} rule: {rule.Pattern}");
            }
        }

        if (context.ApprovalMode == ApprovalMode.ReadOnly)
        {
            if (whole.Contains("$(", StringComparison.Ordinal) || whole.Contains('`', StringComparison.Ordinal) || WritesFile(whole)
                || pairs.Count == 0 || pairs.Any(p => !IsReadOnly(p.Raw)))
            {
                return new PolicyDecision(PolicyVerdict.Deny, "Read-only sessions may only run read-only commands.");
            }

            if (!IsBuiltInEnabled(context, BuiltInPermissionRuleIds.AllowReadOnlyCommands))
            {
                return AllowedByRules(segments, context)
                    ?? new PolicyDecision(PolicyVerdict.Deny, "Automatic read-only shell commands are disabled for this project.");
            }

            return new PolicyDecision(PolicyVerdict.Allow, "Allowed: read-only.");
        }

        if (context.ApprovalMode == ApprovalMode.FullAccess)
        {
            return segments.Count == 0
                ? new PolicyDecision(PolicyVerdict.Deny, "Empty command.")
                : new PolicyDecision(PolicyVerdict.Allow, "Allowed under Full access inside the ticket workspace.");
        }

        var normalizedWhole = string.Join(" && ", segments);
        if (IsBuiltInEnabled(context, BuiltInPermissionRuleIds.AllowApprovedVerification)
            && context.ApprovedCommands.Any(c => Same(c, normalizedWhole) || Same(c, whole)))
        {
            return new PolicyDecision(PolicyVerdict.Allow, "Approved verification command of this project.");
        }

        // Command substitution and file redirection can do anything: never automatic outside Full access.
        if (whole.Contains("$(", StringComparison.Ordinal) || whole.Contains('`', StringComparison.Ordinal) || WritesFile(whole))
        {
            return AllowedByRules(segments, context)
                ?? new PolicyDecision(PolicyVerdict.Ask, "The command writes files or runs nested commands.");
        }

        var reasons = new List<string>();
        foreach (var (raw, segment) in pairs)
        {
            if (IsBuiltInEnabled(context, BuiltInPermissionRuleIds.AllowReadOnlyCommands) && IsReadOnly(raw))
            {
                reasons.Add("read-only");
                continue;
            }

            if (IsBuiltInEnabled(context, BuiltInPermissionRuleIds.AllowDefaultBuildTest) && IsBuildOrTest(segment))
            {
                reasons.Add("build/test");
                continue;
            }

            if (IsBuiltInEnabled(context, BuiltInPermissionRuleIds.AllowApprovedVerification)
                && context.ApprovedCommands.Any(c => Same(c, segment)))
            {
                reasons.Add("approved verification command");
                continue;
            }

            if (MatchRule(segment, PermissionRuleKind.Command, PermissionRuleDecision.Allow, context) is { } rule)
            {
                reasons.Add($"{Scope(rule)} rule");
                continue;
            }

            return new PolicyDecision(PolicyVerdict.Ask, $"`{segment}` needs your approval.");
        }

        return segments.Count == 0
            ? new PolicyDecision(PolicyVerdict.Ask, "Empty command.")
            : new PolicyDecision(PolicyVerdict.Allow, "Allowed: " + string.Join(", ", reasons.Distinct()) + ".");
    }

    /// <summary>The simple commands a "remember" decision should store: every segment not already allowed.</summary>
    public static IReadOnlyList<string> RulePatterns(string? toolName, JsonNode? input, PolicyContext context)
    {
        if (toolName is not null && ShellTools.Contains(toolName))
        {
            var command = ShellCommand.FromInput(input?["command"]);
            if (command is null)
            {
                return [];
            }

            return ShellCommand.Segments(command)
                .Select(raw => (Raw: raw, Normalized: ShellCommand.Normalize(raw)))
                .Where(p => p.Normalized.Length > 0
                            && !IsAutomatic(p.Raw, p.Normalized, context)
                            && MatchRule(p.Normalized, PermissionRuleKind.Command, PermissionRuleDecision.Allow, context) is null)
                .Select(p => p.Normalized)
                .Distinct()
                .ToList();
        }

        return toolName is null ? [] : [toolName];
    }

    public static bool IsShellTool(string? toolName) => toolName is not null && ShellTools.Contains(toolName);

    public static bool IsKanbanShiftMcpTool(string? toolName) =>
        toolName is not null
        && (toolName.StartsWith("mcp__kanbanshift__", StringComparison.OrdinalIgnoreCase)
            || toolName.StartsWith("mcp_kanbanshift_", StringComparison.OrdinalIgnoreCase)
            || toolName.StartsWith("kanbanshift_", StringComparison.OrdinalIgnoreCase));

    public static bool IsReadOnlyTool(string? toolName) =>
        toolName is not null && (ReadTools.Contains(toolName) || IsKanbanShiftMcpTool(toolName));

    private static PolicyDecision EvaluateWrite(string tool, JsonNode? input, PolicyContext context)
    {
        if (context.ApprovalMode == ApprovalMode.ReadOnly)
        {
            return new PolicyDecision(PolicyVerdict.Deny, "Read-only sessions may not edit files.");
        }

        var paths = WritePaths(input).ToList();
        if (paths.Count == 0)
        {
            return new PolicyDecision(context.ApprovalMode == ApprovalMode.FullAccess ? PolicyVerdict.Deny : PolicyVerdict.Ask,
                $"{tool} did not say which file it changes.");
        }

        if (IsBuiltInEnabled(context, BuiltInPermissionRuleIds.DenyCredentials) && paths.Any(IsCredentialPath))
        {
            return new PolicyDecision(PolicyVerdict.Deny, "Agents may not write to credential folders or files.");
        }

        var outside = paths.FirstOrDefault(p => !IsInside(p, context.Workspace));
        var inGitDir = paths.Any(p => IsInGitDir(p, context.Workspace));

        if (IsBuiltInEnabled(context, BuiltInPermissionRuleIds.DenyWorkspaceBoundary))
        {
            if (outside is not null)
            {
                return new PolicyDecision(PolicyVerdict.Deny, $"Writing outside the ticket workspace is not allowed ({outside}).");
            }

            if (inGitDir)
            {
                return new PolicyDecision(PolicyVerdict.Deny, "Agents may not edit the repository's .git folder.");
            }
        }

        if (MatchRule(tool.ToLowerInvariant(), PermissionRuleKind.Tool, PermissionRuleDecision.Deny, context) is { } deny)
        {
            return new PolicyDecision(PolicyVerdict.Deny, $"Denied by a {Scope(deny)} rule: {deny.Pattern}");
        }

        if (context.ApprovalMode == ApprovalMode.Ask)
        {
            return MatchRule(tool.ToLowerInvariant(), PermissionRuleKind.Tool, PermissionRuleDecision.Allow, context) is { } allow
                ? new PolicyDecision(PolicyVerdict.Allow, $"Allowed by a {Scope(allow)} rule.")
                : new PolicyDecision(PolicyVerdict.Ask, "Editing files inside the ticket workspace needs your approval.");
        }

        if (context.ApprovalMode == ApprovalMode.AutoEdits && (outside is not null || inGitDir))
        {
            return MatchRule(tool.ToLowerInvariant(), PermissionRuleKind.Tool, PermissionRuleDecision.Allow, context) is { } allow
                ? new PolicyDecision(PolicyVerdict.Allow, $"Allowed by a {Scope(allow)} rule.")
                : new PolicyDecision(PolicyVerdict.Ask, "Editing files outside the ticket workspace or inside .git needs your approval.");
        }

        return context.ApprovalMode == ApprovalMode.FullAccess
            ? new PolicyDecision(PolicyVerdict.Allow, "Allowed under Full access inside the ticket workspace.")
            : new PolicyDecision(PolicyVerdict.Allow, "Writing inside the ticket workspace is allowed.");
    }

    private static IEnumerable<string> WritePaths(JsonNode? input)
    {
        foreach (var key in new[] { "file_path", "filePath", "notebook_path", "path" })
        {
            if (Str(input?[key]) is { } p)
            {
                yield return p;
            }
        }

        switch (input?["changes"])
        {
            case JsonObject byPath:
                foreach (var (path, _) in byPath)
                {
                    yield return path;
                }

                break;
            case JsonArray list:
                foreach (var change in list)
                {
                    if (Str(change?["path"]) is { } p)
                    {
                        yield return p;
                    }
                }

                break;
        }
    }

    /// <summary>Tier 1. Returns the reason, or null.</summary>
    private static string? Forbidden(string whole, string workspace, IReadOnlySet<string>? disabledBuiltInRules = null)
    {
        if (BuiltInPermissionRuleIds.IsEnabled(disabledBuiltInRules, BuiltInPermissionRuleIds.DenyDownloadAndRun)
            && DownloadAndRun().IsMatch(whole))
        {
            return "Downloading and running a script is never allowed for agents.";
        }

        var denyCredentials = BuiltInPermissionRuleIds.IsEnabled(disabledBuiltInRules, BuiltInPermissionRuleIds.DenyCredentials);
        var denyWorkspaceBoundary = BuiltInPermissionRuleIds.IsEnabled(disabledBuiltInRules, BuiltInPermissionRuleIds.DenyWorkspaceBoundary);
        var denyGitHistory = BuiltInPermissionRuleIds.IsEnabled(disabledBuiltInRules, BuiltInPermissionRuleIds.DenyGitHistoryMutations);
        var denyGitBranch = BuiltInPermissionRuleIds.IsEnabled(disabledBuiltInRules, BuiltInPermissionRuleIds.DenyGitBranchWorktree);
        var denyGitRefRewrite = BuiltInPermissionRuleIds.IsEnabled(disabledBuiltInRules, BuiltInPermissionRuleIds.DenyGitRefRewrite);

        var expanded = ShellCommand.Segments(whole);

        if (denyCredentials || denyWorkspaceBoundary)
        {
            foreach (var candidate in expanded.Prepend(whole))
            {
                foreach (Match m in Redirect().Matches(candidate))
                {
                    var target = m.Groups["target"].Value.Trim('"', '\'');
                    var lower = target.ToLowerInvariant();
                    if (lower is "/dev/null" or "nul" or "$null" or "&1" or "&2")
                    {
                        continue;
                    }

                    if (denyCredentials && IsCredentialPath(target))
                    {
                        return "Agents may not write to credential folders or files.";
                    }

                    if (denyWorkspaceBoundary && !string.IsNullOrWhiteSpace(workspace))
                    {
                        if (!IsInside(target, workspace))
                        {
                            return $"Writing outside the ticket workspace is not allowed ({target}).";
                        }

                        if (IsInGitDir(target, workspace))
                        {
                            return "Agents may not edit the repository's .git folder.";
                        }
                    }
                }
            }
        }

        foreach (var segment in expanded)
        {
            if (denyCredentials && (IsCredentialPath(segment) || CredentialTool().IsMatch(segment)))
            {
                return "Agents may not access credential folders, files or stores.";
            }

            var tokens = ShellCommand.Tokenize(segment).Select(t => t.ToLowerInvariant()).ToList();
            var git = GitSubcommand(tokens, out var args);
            if (git is null)
            {
                continue;
            }

            var reason = git switch
            {
                "push" when denyGitHistory => "git push",
                "commit" when denyGitHistory => "git commit",
                "merge" when denyGitHistory => "git merge",
                "rebase" when denyGitHistory => "git rebase",
                "cherry-pick" when denyGitHistory => "git cherry-pick",
                "reset" when denyGitHistory && args.Contains("--hard") => "git reset --hard",
                "clean" when denyGitHistory => "git clean",
                "checkout" when denyGitBranch && !args.Contains("--") => "switching branches (git checkout)",
                "switch" when denyGitBranch => "switching branches (git switch)",
                "branch" when denyGitBranch && args.Any(a => a is "-d" or "-D" or "--delete" or "-m" or "-M" or "--move" or "-f" or "--force") => "deleting or renaming branches",
                "worktree" when denyGitBranch && args.FirstOrDefault() is "remove" or "prune" or "move" => "removing worktrees",
                "update-ref" when denyGitRefRewrite => "rewriting refs (git update-ref)",
                "filter-branch" or "filter-repo" when denyGitRefRewrite => "rewriting history",
                _ => null,
            };
            if (reason is not null)
            {
                return $"Agents may never run {reason}. Commit, push and branch changes go through KanbanShift's UI.";
            }
        }

        return null;
    }

    /// <summary>`git [-C dir] [-c k=v] sub args…` → sub (null when the segment is not git).</summary>
    private static string? GitSubcommand(List<string> tokens, out List<string> args)
    {
        args = [];
        var i = 0;
        while (i < tokens.Count && tokens[i].Contains('=', StringComparison.Ordinal) && !tokens[i].StartsWith('-'))
        {
            i++;
        }

        if (i >= tokens.Count || ShellCommand.ProgramName(tokens[i]) != "git")
        {
            return null;
        }

        i++;
        while (i < tokens.Count && tokens[i].StartsWith('-'))
        {
            // Options taking a value: -C <dir>, -c <k=v>, --git-dir <d>, --work-tree <d>, --namespace <n>.
            var takesValue = tokens[i] is "-c" or "-C" or "--git-dir" or "--work-tree" or "--namespace";
            i += takesValue ? 2 : 1;
        }

        if (i >= tokens.Count)
        {
            return null;
        }

        args = tokens.Skip(i + 1).ToList();
        return tokens[i];
    }

    private static readonly HashSet<string> SafeGitGlobalFlags = new(StringComparer.Ordinal)
    {
        "--no-pager", "--no-optional-locks", "--literal-pathspecs", "--glob-pathspecs", "--noglob-pathspecs", "--icase-pathspecs",
    };

    private static bool IsAutomatic(string rawSegment, string normalizedSegment, PolicyContext context) =>
        (IsBuiltInEnabled(context, BuiltInPermissionRuleIds.AllowReadOnlyCommands) && IsReadOnly(rawSegment))
        || (IsBuiltInEnabled(context, BuiltInPermissionRuleIds.AllowDefaultBuildTest) && IsBuildOrTest(normalizedSegment))
        || (IsBuiltInEnabled(context, BuiltInPermissionRuleIds.AllowApprovedVerification) && context.ApprovedCommands.Any(c => Same(c, normalizedSegment)));

    private static bool IsBuildOrTest(string segment) => BuildAndTest.Any(p => segment == p || segment.StartsWith(p + " ", StringComparison.Ordinal));

    private static bool IsReadOnly(string rawSegment)
    {
        var tokens = ShellCommand.Tokenize(rawSegment);
        if (tokens.Count == 0)
        {
            return false;
        }

        var rawExecutable = tokens[0];
        // Never auto-allow inline environment overrides (e.g. GIT_PAGER=..., LD_PRELOAD=...) or path-qualified binaries (e.g. ./ls, .\git.exe).
        if ((rawExecutable.Contains('=', StringComparison.Ordinal) && !rawExecutable.StartsWith('-'))
            || rawExecutable.Contains('/', StringComparison.Ordinal)
            || rawExecutable.Contains('\\', StringComparison.Ordinal)
            || rawExecutable.Contains(':', StringComparison.Ordinal)
            || rawExecutable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var program = ShellCommand.ProgramName(rawExecutable);
        var rawArgs = tokens.Skip(1).ToList();
        if (program == "git")
        {
            return IsReadOnlyGit(rawArgs);
        }

        if (!ReadOnlyPrograms.Contains(program))
        {
            return false;
        }

        return program switch
        {
            "find" => !rawArgs.Any(a => a.ToLowerInvariant() is "-exec" or "-execdir" or "-delete" or "-ok" or "-okdir" or "-fprint" or "-fprintf" or "-fprint0" or "-fls"),
            "rg" => !rawArgs.Any(a =>
            {
                var l = a.ToLowerInvariant();
                return l is "--pre" or "--pre-glob" || l.StartsWith("--pre=", StringComparison.Ordinal) || l.StartsWith("--pre-glob=", StringComparison.Ordinal);
            }),
            "sort" => !rawArgs.Any(a =>
            {
                var l = a.ToLowerInvariant();
                if (l is "--output" or "--compress-program" || l.StartsWith("--output=", StringComparison.Ordinal)
                    || l.StartsWith("--compress-program=", StringComparison.Ordinal))
                {
                    return true;
                }

                return a.StartsWith('-') && !a.StartsWith("--", StringComparison.Ordinal) && a.Length > 1 && a[1..].Contains('o');
            }),
            "less" => !rawArgs.Any(a =>
            {
                var l = a.ToLowerInvariant();
                return l is "--log-file" || l.StartsWith("--log-file=", StringComparison.Ordinal)
                    || a.StartsWith("-o", StringComparison.Ordinal) || a.StartsWith("-O", StringComparison.Ordinal);
            }),
            "uniq" => HasAtMostOnePositionalArg(rawArgs, static flag => flag is "-f" or "-s" or "-w" or "--skip-fields" or "--skip-chars" or "--check-chars"),
            "where-object" or "select-object" or "sort-object" or "format-table" => !rawArgs.Any(a => a.Contains('{', StringComparison.Ordinal) || a.Contains('}', StringComparison.Ordinal)),
            _ => true,
        };
    }

    private static bool IsReadOnlyGit(List<string> rawArgs)
    {
        var i = 0;
        while (i < rawArgs.Count && rawArgs[i].StartsWith('-'))
        {
            if (!SafeGitGlobalFlags.Contains(rawArgs[i]))
            {
                return false;
            }

            i++;
        }

        if (i >= rawArgs.Count)
        {
            return false;
        }

        var sub = rawArgs[i].ToLowerInvariant();
        var subArgs = rawArgs.Skip(i + 1).ToList();
        if (ReadOnlyGit.Contains(sub))
        {
            return !subArgs.Any(a =>
            {
                var l = a.ToLowerInvariant();
                return l.StartsWith("--output", StringComparison.Ordinal)
                    || l is "--ext-diff" or "--textconv" or "--paginate" or "--open-files-in-pager" or "--exec"
                    || l.StartsWith("--open-files-in-pager=", StringComparison.Ordinal)
                    || l.StartsWith("--exec=", StringComparison.Ordinal)
                    || a is "-o" or "-p" or "-O"
                    || a.StartsWith("-O", StringComparison.Ordinal);
            });
        }

        var lowerArgs = subArgs.Select(a => a.ToLowerInvariant()).ToList();
        return sub switch
        {
            "branch" => lowerArgs.All(a => a is "-a" or "-r" or "-v" or "-vv" or "--list" or "--show-current" or "--all" or "--remotes" or "--verbose"),
            "remote" => lowerArgs.All(a => a is "-v" or "--verbose"),
            "stash" => lowerArgs.FirstOrDefault() is "list" or "show"
                       && !lowerArgs.Any(a => a.StartsWith("--output", StringComparison.Ordinal) || a is "--ext-diff" or "--textconv"),
            _ => false,
        };
    }

    private static bool HasAtMostOnePositionalArg(List<string> args, Func<string, bool> takesValue)
    {
        var positionals = 0;
        var afterDashDash = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (!afterDashDash && arg == "--")
            {
                afterDashDash = true;
                continue;
            }

            if (!afterDashDash && arg.StartsWith('-') && arg.Length > 1)
            {
                if (takesValue(arg))
                {
                    i++;
                }

                continue;
            }

            positionals++;
            if (positionals > 1)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Output redirection to a file (not 2>&amp;1, not the null device).</summary>
    private static bool WritesFile(string commandLine)
    {
        foreach (Match m in Redirect().Matches(commandLine))
        {
            var target = m.Groups["target"].Value.Trim('"', '\'').ToLowerInvariant();
            if (target is not ("/dev/null" or "nul" or "$null" or "&1" or "&2"))
            {
                return true;
            }
        }

        return commandLine.Contains("tee ", StringComparison.OrdinalIgnoreCase)
            || commandLine.Contains("out-file", StringComparison.OrdinalIgnoreCase)
            || commandLine.Contains("set-content", StringComparison.OrdinalIgnoreCase);
    }

    private static PolicyDecision? AllowedByRules(List<string> segments, PolicyContext context) =>
        segments.Count > 0 && segments.All(s => MatchRule(s, PermissionRuleKind.Command, PermissionRuleDecision.Allow, context) is not null)
            ? new PolicyDecision(PolicyVerdict.Allow, "Allowed by your rules.")
            : null;

    private static PolicyDecision? ToolRules(string tool, PolicyContext context)
    {
        if (MatchRule(tool.ToLowerInvariant(), PermissionRuleKind.Tool, PermissionRuleDecision.Deny, context) is { } deny)
        {
            return new PolicyDecision(PolicyVerdict.Deny, $"Denied by a {Scope(deny)} rule: {deny.Pattern}");
        }

        return MatchRule(tool.ToLowerInvariant(), PermissionRuleKind.Tool, PermissionRuleDecision.Allow, context) is { } allow
            ? new PolicyDecision(PolicyVerdict.Allow, $"Allowed by a {Scope(allow)} rule.")
            : null;
    }

    /// <summary>Exact match, or prefix match when the pattern ends with <c>*</c> (on a word boundary).</summary>
    private static PermissionRuleDto? MatchRule(string value, PermissionRuleKind kind, PermissionRuleDecision decision, PolicyContext context) =>
        context.Rules.FirstOrDefault(r => r.Kind == kind && r.Decision == decision && Matches(r.Pattern, value));

    internal static bool Matches(string pattern, string value)
    {
        var p = NormalizePattern(pattern);
        if (p.EndsWith('*'))
        {
            var prefix = p[..^1];
            return value.StartsWith(prefix, StringComparison.Ordinal) || value == prefix.TrimEnd();
        }

        return value == p;
    }

    public static string NormalizePattern(string pattern) => string.Join(' ', pattern.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));

    internal static string? ForbiddenAllowPatternReason(string pattern, string? workspace, IReadOnlySet<string>? disabledBuiltInRules = null)
    {
        var normalized = NormalizePattern(pattern);
        if (normalized.Length == 0)
        {
            return null;
        }

        var effectiveWorkspace = string.IsNullOrWhiteSpace(workspace)
            ? Path.Combine(Path.GetTempPath(), "kanbanshift-policy-workspace")
            : workspace;

        var direct = Forbidden(ShellCommand.Unwrap(normalized), effectiveWorkspace, disabledBuiltInRules);
        if (direct is not null)
        {
            return direct;
        }

        if (normalized.EndsWith('*'))
        {
            var withoutTrailingStar = normalized[..^1].TrimEnd();
            if (withoutTrailingStar.Length > 0)
            {
                var prefixReason = Forbidden(ShellCommand.Unwrap(withoutTrailingStar), effectiveWorkspace, disabledBuiltInRules);
                if (prefixReason is not null)
                {
                    return prefixReason;
                }
            }
        }

        if (normalized.Contains('*', StringComparison.Ordinal))
        {
            var expandedWildcard = normalized.Replace("*", "wildcard", StringComparison.Ordinal);
            var expandedReason = Forbidden(ShellCommand.Unwrap(expandedWildcard), effectiveWorkspace, disabledBuiltInRules);
            if (expandedReason is not null)
            {
                return expandedReason;
            }
        }

        return null;
    }

    private static bool Same(string a, string b) => NormalizePattern(ShellCommand.Unwrap(a)) == NormalizePattern(b);

    private static string Scope(PermissionRuleDto rule) => rule.TicketId is null ? "project" : "ticket";

    private static bool IsInside(string path, string workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace))
        {
            return false;
        }

        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
            var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
            return full.Equals(root, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsInGitDir(string path, string workspace)
    {
        var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(workspace, path));
        var gitDir = Path.Combine(Path.GetFullPath(workspace), ".git");
        return full.Equals(gitDir, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(gitDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsCredentialPath(string text) => CredentialPath().IsMatch(text.Replace('/', '\\'));

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    [GeneratedRegex(@"(^|[\\\s""'=])(\.ssh|\.aws|\.azure|\.gnupg|\.kube|\.docker|\.config\\gcloud|\.gemini)(\\|$|[\s""'])|\.git-credentials|\.netrc\b|\.npmrc\b|\.pypirc\b|\\\.claude\\\.credentials|\\\.codex\\auth\.json|\\microsoft\\(credentials|protect|vault)\\|\\kanbanshift\\providers\\|id_(rsa|ed25519|ecdsa)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CredentialPath();

    [GeneratedRegex(@"^\s*(cmdkey|vaultcmd|(/usr/bin/)?security)\b|get-storedcredential|credentialmanager|git\s+credential\b|security\s+find-", RegexOptions.IgnoreCase)]
    private static partial Regex CredentialTool();

    [GeneratedRegex(@"\b(curl|wget|iwr|irm|invoke-webrequest|invoke-restmethod)\b[^|]*\|\s*(sudo\s+)?(sh|bash|zsh|iex|invoke-expression|powershell|pwsh|python3?|node|cmd)\b|\b(iex|invoke-expression)\b\s*[\(\s]\s*\(?\s*(iwr|irm|invoke-webrequest|invoke-restmethod|new-object\s+(system\.)?net\.webclient)|downloadstring\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex DownloadAndRun();

    [GeneratedRegex(@"(?<![\d&])(\d?>>?)\s*(?<target>(""[^""]*""|'[^']*'|[^\s;|&]+))")]
    private static partial Regex Redirect();
}
