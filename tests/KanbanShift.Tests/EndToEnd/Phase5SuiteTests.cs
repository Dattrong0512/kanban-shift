using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.Automation;
using KanbanShift.Modules.Automation.Contracts;
using KanbanShift.Modules.Git;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.McpProxy;
using KanbanShift.Modules.Providers.Agents;
using KanbanShift.Modules.Providers.Codex;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Providers.Gemini;
using KanbanShift.Modules.Sessions;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

/// <summary>
/// Phase 5 verification suite:
/// 1. Changes view Git backend (dirty-tree branch switch refusal, stage/unstage + untracked folder tree,
///    commit message generation without auto-committing, staged-only commit, push without --force, merge with dirty/conflict safety).
/// 2. Per-project switchable built-in D15 rules (all ON by default, confirmation required to disable denials,
///    Layer 1 CLI + Layer 2 host Policy enforcement, and .kanbanshift/permissions.json reconciliation).
/// 3. MCP tools catalog with plain-English explanations, parameters, scope, usage guidance, and Jira availability.
/// </summary>
public sealed class Phase5SuiteTests
{
    private static readonly string Workspace = TestOs.Rooted(@"C:\ks\wt\p1\PROJ-1");

    private static GitService Git() => new(new SecretRedactor());

    private static async Task<(HostFixture F, string Cookie, string Csrf, string ProjectId)> SetupProjectAsync(GitTestRepo repo)
    {
        var f = await HostFixture.StartAsync();
        var (cookie, csrf) = await f.LoginAsync();

        using var res = await SendAsync(f, cookie, csrf, HttpMethod.Post, "/api/projects", new { path = repo.Path });
        res.EnsureSuccessStatusCode();

        var id = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        return (f, cookie, csrf, id);
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HostFixture f,
        string cookie,
        string csrf,
        HttpMethod method,
        string path,
        object? body = null)
    {
        using var c = f.Client();
        var req = new HttpRequestMessage(method, path);

        if (body is not null)
        {
            req.Content = JsonContent.Create(body);
        }

        req.Headers.Add("Cookie", cookie);
        req.Headers.Add("Origin", f.Origin);
        req.Headers.Add(LocalSecurityMiddleware.CsrfHeader, csrf);
        return await c.SendAsync(req);
    }

    private static ResolvedProfile Profile(ProviderKind kind) =>
        new(kind, $@"C:\bin\{kind}.exe", "p1", ProfileAuthMode.Subscription, null, kind == ProviderKind.Codex ? "gpt-6.2-sol" : "sonnet", null);

    private static PolicyContext Context(
        ApprovalMode mode,
        IReadOnlySet<string>? disabledBuiltIns = null,
        IReadOnlyList<PermissionRuleDto>? rules = null,
        params string[] approved) =>
        new(Workspace, approved, rules ?? [], mode, disabledBuiltIns);

    private static PermissionRuleDto Rule(string pattern, PermissionRuleDecision decision, PermissionRuleKind kind = PermissionRuleKind.Command) =>
        new("r-" + pattern, "p1", null, kind, PermissionPolicy.NormalizePattern(pattern), decision, "settings", 0);

    // ================================================================ 1. Changes View Git Backend

    [Fact]
    public async Task Stage_and_unstage_handle_files_untracked_folders_and_unborn_head()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var git = Git();
        repo.Write("src/app.txt", "modified\n");
        repo.Write("extras/SKILL.md", "# Skill\n");
        repo.Write("extras/README.md", "# Readme\n");
        repo.Write("extras/nested/config.json", "{}\n");

        // Status lists every untracked file so the UI can build an expandable folder tree.
        var initial = await git.GetStatusAsync(repo.Path);
        Assert.Contains(initial.Files, f => f.Path == "extras/SKILL.md" && f.Kind == FileChangeKind.Untracked);
        Assert.Contains(initial.Files, f => f.Path == "extras/README.md" && f.Kind == FileChangeKind.Untracked);
        Assert.Contains(initial.Files, f => f.Path == "extras/nested/config.json" && f.Kind == FileChangeKind.Untracked);

        // Stage the entire untracked folder by directory path.
        var afterFolderStage = await git.StageAsync(repo.Path, ["extras"]);
        Assert.Contains(afterFolderStage.Files, f => f.Path == "extras/SKILL.md" && f.Kind == FileChangeKind.Staged);
        Assert.Contains(afterFolderStage.Files, f => f.Path == "extras/README.md" && f.Kind == FileChangeKind.Staged);
        Assert.Contains(afterFolderStage.Files, f => f.Path == "extras/nested/config.json" && f.Kind == FileChangeKind.Staged);
        Assert.DoesNotContain(afterFolderStage.Files, f => f.Kind == FileChangeKind.Untracked);

        // Unstage one file from the folder; it returns to Untracked while siblings stay Staged.
        var afterSingleUnstage = await git.UnstageAsync(repo.Path, ["extras/README.md"]);
        Assert.Contains(afterSingleUnstage.Files, f => f.Path == "extras/README.md" && f.Kind == FileChangeKind.Untracked);
        Assert.Contains(afterSingleUnstage.Files, f => f.Path == "extras/SKILL.md" && f.Kind == FileChangeKind.Staged);

        // Stage and unstage a tracked modification.
        var stagedTracked = await git.StageAsync(repo.Path, ["src/app.txt"]);
        Assert.Contains(stagedTracked.Files, f => f.Path == "src/app.txt" && f.Kind == FileChangeKind.Staged);
        var unstagedTracked = await git.UnstageAsync(repo.Path, ["src/app.txt"]);
        Assert.Contains(unstagedTracked.Files, f => f.Path == "src/app.txt" && f.Kind == FileChangeKind.Unstaged);

        // Unborn HEAD (brand-new repo with zero commits) unstages cleanly via git rm --cached.
        var emptyDir = Directory.CreateTempSubdirectory("ks-unborn-");
        try
        {
            await GitTestRepo.RunAsync(emptyDir.FullName, "init", "-q", "-b", "main");
            await File.WriteAllTextAsync(Path.Combine(emptyDir.FullName, "first.txt"), "hello\n");

            var s1 = await git.StageAsync(emptyDir.FullName, ["first.txt"]);
            Assert.Contains(s1.Files, f => f.Path == "first.txt" && f.Kind == FileChangeKind.Staged);

            var s2 = await git.UnstageAsync(emptyDir.FullName, ["first.txt"]);
            Assert.Contains(s2.Files, f => f.Path == "first.txt" && f.Kind == FileChangeKind.Untracked);
        }
        finally
        {
            if (emptyDir.Exists)
            {
                foreach (var file in Directory.EnumerateFiles(emptyDir.FullName, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                emptyDir.Delete(recursive: true);
            }
        }
    }

    [Fact]
    public async Task Generate_commit_message_summarizes_changes_and_never_auto_commits()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var (f, cookie, csrf, id) = await SetupProjectAsync(repo);
        await using var _ = f;

        var beforeCount = (await repo.GitAsync("rev-list", "--count", "HEAD")).Trim();
        repo.Write("src/app.txt", "changed line\n");
        repo.Write("extras/SKILL.md", "# Skill\n");

        // Before staging anything, generator summarizes current working tree without committing.
        using var unstagedRes = await SendAsync(f, cookie, csrf, HttpMethod.Post, $"/api/projects/{id}/git/commit-message", new
        {
            ticketKey = "PROJ-42",
            ticketTitle = "Add changes drawer",
        });
        Assert.Equal(HttpStatusCode.OK, unstagedRes.StatusCode);
        var unstagedBody = await unstagedRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(unstagedBody.GetProperty("fromStaged").GetBoolean());
        Assert.Equal(2, unstagedBody.GetProperty("fileCount").GetInt32());
        Assert.Contains("PROJ-42", unstagedBody.GetProperty("message").GetString()!, StringComparison.Ordinal);

        // Stage one file; generator now prefers staged files only and still never commits.
        using var stageRes = await SendAsync(f, cookie, csrf, HttpMethod.Post, $"/api/projects/{id}/git/stage", new
        {
            paths = new[] { "extras/SKILL.md" },
        });
        Assert.Equal(HttpStatusCode.OK, stageRes.StatusCode);

        using var stagedRes = await SendAsync(f, cookie, csrf, HttpMethod.Post, $"/api/projects/{id}/git/commit-message", new
        {
            ticketKey = "PROJ-42",
        });
        Assert.Equal(HttpStatusCode.OK, stagedRes.StatusCode);
        var stagedBody = await stagedRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(stagedBody.GetProperty("fromStaged").GetBoolean());
        Assert.Equal(1, stagedBody.GetProperty("fileCount").GetInt32());
        Assert.Contains("PROJ-42", stagedBody.GetProperty("message").GetString()!, StringComparison.Ordinal);

        // D26 guarantee: commit count did NOT change.
        var afterCount = (await repo.GitAsync("rev-list", "--count", "HEAD")).Trim();
        Assert.Equal(beforeCount, afterCount);
    }

    [Fact]
    public async Task Commit_staged_honors_hooks_rejects_empty_stage_and_leaves_unstaged_files_alone()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var (f, cookie, csrf, id) = await SetupProjectAsync(repo);
        await using var _ = f;

        repo.Write("src/app.txt", "unstaged change\n");
        repo.Write("staged.txt", "ready\n");

        // Nothing staged yet -> 400 nothing_staged.
        using var emptyCommit = await SendAsync(f, cookie, csrf, HttpMethod.Post, $"/api/projects/{id}/git/commit", new
        {
            message = "PROJ-1: empty",
            stagedOnly = true,
        });
        Assert.Equal(HttpStatusCode.BadRequest, emptyCommit.StatusCode);
        Assert.Equal("nothing_staged", (await emptyCommit.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        // Stage staged.txt only, then commit stagedOnly.
        using var stage = await SendAsync(f, cookie, csrf, HttpMethod.Post, $"/api/projects/{id}/git/stage", new
        {
            paths = new[] { "staged.txt" },
        });
        Assert.Equal(HttpStatusCode.OK, stage.StatusCode);

        using var commitRes = await SendAsync(f, cookie, csrf, HttpMethod.Post, $"/api/projects/{id}/git/commit", new
        {
            message = "PROJ-1: staged only",
            stagedOnly = true,
        });
        Assert.Equal(HttpStatusCode.OK, commitRes.StatusCode);

        var committedFiles = await repo.GitAsync("show", "--name-status", "--format=", "HEAD");
        Assert.Contains("A\tstaged.txt", committedFiles, StringComparison.Ordinal);
        Assert.DoesNotContain("src/app.txt", committedFiles, StringComparison.Ordinal);

        // Failing pre-commit hook blocks CommitStagedAsync.
        var hook = Path.Combine(repo.Path, ".git", "hooks", "pre-commit");
        await File.WriteAllTextAsync(hook, "#!/bin/sh\necho 'hook blocked' >&2\nexit 1\n", new UTF8Encoding(false));
        TestOs.MakeExecutable(hook);
        using var stageSecond = await SendAsync(f, cookie, csrf, HttpMethod.Post, $"/api/projects/{id}/git/stage", new
        {
            paths = new[] { "src/app.txt" },
        });
        Assert.Equal(HttpStatusCode.OK, stageSecond.StatusCode);

        using var blocked = await SendAsync(f, cookie, csrf, HttpMethod.Post, $"/api/projects/{id}/git/commit", new
        {
            message = "PROJ-1: blocked by hook",
            stagedOnly = true,
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blocked.StatusCode);
        var blockedJson = await blocked.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("commit_failed", blockedJson.GetProperty("code").GetString());
        Assert.Contains("hook blocked", blockedJson.GetProperty("detail").GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dirty_tree_branch_switch_is_refused_over_http_without_stashing()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("branch", "feature/clean");
        var (f, cookie, csrf, id) = await SetupProjectAsync(repo);
        await using var _ = f;

        repo.Write("src/app.txt", "dirty local edit\n");

        using var res = await SendAsync(f, cookie, csrf, HttpMethod.Post, $"/api/projects/{id}/git/switch", new
        {
            branch = "feature/clean",
        });
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("dirty", body.GetProperty("code").GetString());
        Assert.Equal("main", (await Git().GetStatusAsync(repo.Path)).Branch);
        Assert.Equal("dirty local edit\n", File.ReadAllText(Path.Combine(repo.Path, "src", "app.txt")));
    }

    [Fact]
    public async Task Merge_endpoint_merges_cleanly_refuses_dirty_tree_and_aborts_conflicts_cleanly()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var (f, cookie, csrf, id) = await SetupProjectAsync(repo);
        await using var _ = f;

        // Create a clean feature branch with a new file.
        await repo.GitAsync("switch", "-q", "-c", "feature/clean-add");
        repo.Write("feature.txt", "hello from feature\n");
        await repo.GitAsync("add", "feature.txt");
        await repo.GitAsync("commit", "-q", "-m", "feat: add feature.txt");

        // Create a conflicting branch modifying src/app.txt.
        await repo.GitAsync("switch", "-q", "main");
        await repo.GitAsync("switch", "-q", "-c", "feature/conflict");
        repo.Write("src/app.txt", "conflict branch version\n");
        await repo.GitAsync("add", "src/app.txt");
        await repo.GitAsync("commit", "-q", "-m", "feat: conflict edit");

        // Return to main and make a diverging edit to src/app.txt.
        await repo.GitAsync("switch", "-q", "main");
        repo.Write("src/app.txt", "main branch version\n");
        await repo.GitAsync("add", "src/app.txt");
        await repo.GitAsync("commit", "-q", "-m", "main: diverging edit");

        // 1. Dirty working tree is refused with 409 dirty.
        repo.Write("README.md", "dirty edit\n");
        using var dirtyMerge = await SendAsync(f, cookie, csrf, HttpMethod.Post, $"/api/projects/{id}/git/merge", new
        {
            sourceBranch = "feature/clean-add",
        });
        Assert.Equal(HttpStatusCode.Conflict, dirtyMerge.StatusCode);
        Assert.Equal("dirty", (await dirtyMerge.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        // Restore README.md so tree is clean.
        await repo.GitAsync("checkout", "--", "README.md");

        // 2. Conflicting merge is aborted automatically leaving working tree clean.
        using var conflictMerge = await SendAsync(f, cookie, csrf, HttpMethod.Post, $"/api/projects/{id}/git/merge", new
        {
            sourceBranch = "feature/conflict",
        });
        Assert.Equal(HttpStatusCode.Conflict, conflictMerge.StatusCode);
        Assert.Equal("merge_conflict", (await conflictMerge.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        var afterConflictStatus = await Git().GetStatusAsync(repo.Path);
        Assert.True(afterConflictStatus.IsClean);

        // 3. Clean merge succeeds explicitly.
        var cleanPreview = await Git().PreviewMergeAsync(repo.Path, "feature/clean-add");
        using var okMerge = await SendAsync(f, cookie, csrf, HttpMethod.Post, $"/api/projects/{id}/git/merge", new
        {
            sourceBranch = "feature/clean-add",
            previewToken = cleanPreview.PreviewToken,
        });
        Assert.Equal(HttpStatusCode.OK, okMerge.StatusCode);
        var okJson = await okMerge.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("feature/clean-add", okJson.GetProperty("sourceBranch").GetString());
        Assert.Equal("main", okJson.GetProperty("targetBranch").GetString());
        Assert.False(okJson.GetProperty("alreadyUpToDate").GetBoolean());
        Assert.True(File.Exists(Path.Combine(repo.Path, "feature.txt")));
    }

    // ================================================================ 2. Switchable Built-in D15 Rules

    [Fact]
    public async Task Built_in_rules_default_to_on_require_confirmation_to_disable_denials_and_isolate_projects()
    {
        using var repoA = await GitTestRepo.CreateAsync();
        using var repoB = await GitTestRepo.CreateAsync();
        var (f, cookie, csrf, projectA) = await SetupProjectAsync(repoA);
        await using var _ = f;

        using var addB = await SendAsync(f, cookie, csrf, HttpMethod.Post, "/api/projects", new { path = repoB.Path });
        addB.EnsureSuccessStatusCode();
        var projectB = (await addB.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        // All built-in rules start ON by default.
        using var getA = await SendAsync(f, cookie, csrf, HttpMethod.Get, $"/api/projects/{projectA}/permission-rules");
        Assert.Equal(HttpStatusCode.OK, getA.StatusCode);
        var initialA = await getA.Content.ReadFromJsonAsync<JsonElement>();
        var rulesA = initialA.GetProperty("builtIn").GetProperty("rules").EnumerateArray().ToList();
        Assert.Equal(PermissionPolicy.BuiltInCatalog.Count, rulesA.Count);
        Assert.All(rulesA, r => Assert.True(r.GetProperty("enabled").GetBoolean()));

        // Every denial rule carries a non-empty riskWarning.
        var denyRules = rulesA.Where(r => r.GetProperty("tier").GetString() == "deny").ToList();
        Assert.Equal(6, denyRules.Count);
        Assert.All(denyRules, r => Assert.False(string.IsNullOrWhiteSpace(r.GetProperty("riskWarning").GetString())));

        // Turning OFF a built-in denial WITHOUT confirmation returns 409 confirmation_required.
        var denyUrl = $"/api/projects/{projectA}/permission-rules/built-in/{BuiltInPermissionRuleIds.DenyGitHistoryMutations}";
        using var unconfirmed = await SendAsync(f, cookie, csrf, HttpMethod.Put, denyUrl, new
        {
            enabled = false,
            confirmDisableDenial = false,
        });
        Assert.Equal(HttpStatusCode.Conflict, unconfirmed.StatusCode);
        Assert.Equal("confirmation_required", (await unconfirmed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        // Turning OFF WITH confirmation succeeds and persists.
        using var confirmed = await SendAsync(f, cookie, csrf, HttpMethod.Put, denyUrl, new
        {
            enabled = false,
            confirmDisableDenial = true,
        });
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var afterDisableA = await confirmed.Content.ReadFromJsonAsync<JsonElement>();
        var disabledRuleA = afterDisableA.GetProperty("builtIn").GetProperty("rules").EnumerateArray()
            .Single(r => r.GetProperty("id").GetString() == BuiltInPermissionRuleIds.DenyGitHistoryMutations);
        Assert.False(disabledRuleA.GetProperty("enabled").GetBoolean());

        // Turning OFF an auto-allow rule succeeds without confirmation.
        var allowUrl = $"/api/projects/{projectA}/permission-rules/built-in/{BuiltInPermissionRuleIds.AllowDefaultBuildTest}";
        using var allowOff = await SendAsync(f, cookie, csrf, HttpMethod.Put, allowUrl, new
        {
            enabled = false,
            confirmDisableDenial = false,
        });
        Assert.Equal(HttpStatusCode.OK, allowOff.StatusCode);

        // Project B stays completely unaffected (all ON).
        using var getB = await SendAsync(f, cookie, csrf, HttpMethod.Get, $"/api/projects/{projectB}/permission-rules");
        var initialB = await getB.Content.ReadFromJsonAsync<JsonElement>();
        Assert.All(initialB.GetProperty("builtIn").GetProperty("rules").EnumerateArray(),
            r => Assert.True(r.GetProperty("enabled").GetBoolean()));

        // Re-enabling the denial rule needs no confirmation and restores enabled = true.
        using var reenable = await SendAsync(f, cookie, csrf, HttpMethod.Put, denyUrl, new
        {
            enabled = true,
            confirmDisableDenial = false,
        });
        Assert.Equal(HttpStatusCode.OK, reenable.StatusCode);
        var afterReenable = await reenable.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(afterReenable.GetProperty("builtIn").GetProperty("rules").EnumerateArray()
            .Single(r => r.GetProperty("id").GetString() == BuiltInPermissionRuleIds.DenyGitHistoryMutations)
            .GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public void PermissionPolicy_and_layer1_cli_generators_honor_disabled_built_in_rules()
    {
        var disabledGitHistory = new HashSet<string>(StringComparer.Ordinal)
        {
            BuiltInPermissionRuleIds.DenyGitHistoryMutations,
        };
        var disabledBuild = new HashSet<string>(StringComparer.Ordinal)
        {
            BuiltInPermissionRuleIds.AllowDefaultBuildTest,
        };
        var disabledMcp = new HashSet<string>(StringComparer.Ordinal)
        {
            BuiltInPermissionRuleIds.AllowKanbanShiftMcp,
        };

        // Layer 2 host policy: disabling deny.git_history_mutations stops denying git commit/push,
        // while keeping other built-in denials (branch switch, credentials) enforced!
        Assert.Equal(PolicyVerdict.Deny,
            PermissionPolicy.Evaluate("Bash", new JsonObject { ["command"] = "git commit -m ok" }, Context(ApprovalMode.Ask)).Verdict);
        Assert.Equal(PolicyVerdict.Ask,
            PermissionPolicy.Evaluate("Bash", new JsonObject { ["command"] = "git commit -m ok" }, Context(ApprovalMode.Ask, disabledGitHistory)).Verdict);
        Assert.Equal(PolicyVerdict.Allow,
            PermissionPolicy.Evaluate("Bash", new JsonObject { ["command"] = "git commit -m ok" }, Context(ApprovalMode.FullAccess, disabledGitHistory)).Verdict);
        Assert.Equal(PolicyVerdict.Allow,
            PermissionPolicy.Evaluate("Bash", new JsonObject { ["command"] = "git commit -m ok" },
                Context(ApprovalMode.Ask, disabledGitHistory, [Rule("git commit *", PermissionRuleDecision.Allow)])).Verdict);
        Assert.Equal(PolicyVerdict.Deny,
            PermissionPolicy.Evaluate("Bash", new JsonObject { ["command"] = "git switch other" }, Context(ApprovalMode.FullAccess, disabledGitHistory)).Verdict);
        Assert.Equal(PolicyVerdict.Deny,
            PermissionPolicy.Evaluate("Bash", new JsonObject { ["command"] = "cmdkey /list" }, Context(ApprovalMode.FullAccess, disabledGitHistory)).Verdict);

        // Layer 2 host policy: disabling auto-allow rules falls back to Ask.
        Assert.Equal(PolicyVerdict.Allow,
            PermissionPolicy.Evaluate("Bash", new JsonObject { ["command"] = "dotnet test" }, Context(ApprovalMode.Ask)).Verdict);
        Assert.Equal(PolicyVerdict.Ask,
            PermissionPolicy.Evaluate("Bash", new JsonObject { ["command"] = "dotnet test" }, Context(ApprovalMode.Ask, disabledBuild)).Verdict);
        Assert.Equal(PolicyVerdict.Ask,
            PermissionPolicy.Evaluate("mcp__kanbanshift__kanbanshift_get_plan", new JsonObject(), Context(ApprovalMode.Ask, disabledMcp)).Verdict);

        // Layer 1 Claude Code CLI rules omit git commit/push when deny.git_history_mutations is disabled.
        var claudeSpec = new AgentSessionSpec("s1", Workspace, AgentMode.Write, Profile(ProviderKind.ClaudeCode), "sonnet", null, null, null, null, null,
            ApprovalMode.Ask)
        {
            DisabledBuiltInRules = disabledGitHistory,
        };
        var claudeArgs = ClaudeCodeAgent.BuildArguments(claudeSpec, "cli-1", @"C:\tmp\mcp.json", @"C:\tmp\settings.json");
        var disallowed = claudeArgs[claudeArgs.IndexOf("--disallowedTools") + 1].Split(',');
        Assert.DoesNotContain("Bash(git commit)", disallowed);
        Assert.DoesNotContain("Bash(git push)", disallowed);
        Assert.Contains("Bash(git switch)", disallowed);
        Assert.Contains("Bash(cmdkey)", disallowed);
        var claudeSettingsDeny = ClaudeCodeAgent.BuildSettings(disabledGitHistory)["permissions"]!["deny"]!
            .AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.DoesNotContain("Bash(git commit *)", claudeSettingsDeny);
        Assert.Contains("Bash(cmdkey *)", claudeSettingsDeny);

        // Layer 1 Codex Starlark rules omit disabled git history rules and keep others.
        var codexRules = CodexRules.BuildContent(disabledGitHistory);
        Assert.DoesNotContain("\"git\", \"commit\"", codexRules, StringComparison.Ordinal);
        Assert.DoesNotContain("\"git\", \"push\"", codexRules, StringComparison.Ordinal);
        Assert.Contains("\"git\", \"switch\"", codexRules, StringComparison.Ordinal);
        Assert.Contains("\"cmdkey\"", codexRules, StringComparison.Ordinal);

        // Layer 1 Gemini TOML policy omits disabled git history rules and keep others.
        var geminiToml = GeminiPolicy.BuildToml(AgentMode.Write, disabledGitHistory);
        Assert.DoesNotContain("\"git commit\"", geminiToml, StringComparison.Ordinal);
        Assert.DoesNotContain("\"git push\"", geminiToml, StringComparison.Ordinal);
        Assert.Contains("\"git switch\"", geminiToml, StringComparison.Ordinal);
        Assert.Contains("\"cmdkey\"", geminiToml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Repo_permissions_manifest_reconciles_when_built_in_denial_is_toggled()
    {
        await using var env = await SessionsTests.SetupAsync();
        var dir = Directory.CreateDirectory(Path.Combine(env.Repo.Path, ".kanbanshift")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(dir, "permissions.json"),
            """
            {
              "rules": [
                {
                  "decision": "allow",
                  "kind": "command",
                  "pattern": "git commit *"
                }
              ]
            }
            """,
            new UTF8Encoding(false));

        // 1. While deny.git_history_mutations is ON, repo allow rule "git commit *" is rejected with validationError.
        var initialSuggestions = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/agent-config/suggestions");
        var initialItem = Assert.Single(initialSuggestions.GetProperty("permissions").EnumerateArray());
        Assert.False(string.IsNullOrWhiteSpace(initialItem.GetProperty("validationError").GetString()));
        Assert.Equal(JsonValueKind.Null, initialItem.GetProperty("content").ValueKind);

        // 2. Disable deny.git_history_mutations (with confirmation) -> suggestion becomes valid and trustable.
        var denyUrl = $"/api/projects/{env.ProjectId}/permission-rules/built-in/{BuiltInPermissionRuleIds.DenyGitHistoryMutations}";
        await env.Ctx.JsonAsync(HttpMethod.Put, denyUrl, new
        {
            enabled = false,
            confirmDisableDenial = true,
        });

        var afterOffSuggestions = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/agent-config/suggestions");
        var validItem = Assert.Single(afterOffSuggestions.GetProperty("permissions").EnumerateArray());
        Assert.Equal("new", validItem.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, validItem.GetProperty("validationError").ValueKind);

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/agent-config/suggestions/trust", new
        {
            category = "permissions",
            name = validItem.GetProperty("name").GetString(),
            sourceHash = validItem.GetProperty("sourceHash").GetString(),
        });

        var rulesAfterTrust = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/permission-rules");
        Assert.Contains(rulesAfterTrust.GetProperty("rules").EnumerateArray(),
            r => r.GetProperty("pattern").GetString() == "git commit *");

        // 3. Re-enable deny.git_history_mutations -> conflicting repo-backed allow rule is reconciled (disabled).
        await env.Ctx.JsonAsync(HttpMethod.Put, denyUrl, new
        {
            enabled = true,
            confirmDisableDenial = false,
        });

        var rulesAfterReenable = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/permission-rules");
        Assert.DoesNotContain(rulesAfterReenable.GetProperty("rules").EnumerateArray(),
            r => r.GetProperty("pattern").GetString() == "git commit *");

        var finalSuggestions = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/agent-config/suggestions");
        var invalidAgain = Assert.Single(finalSuggestions.GetProperty("permissions").EnumerateArray());
        Assert.False(string.IsNullOrWhiteSpace(invalidAgain.GetProperty("validationError").GetString()));
    }

    // ================================================================ 3. MCP Tools Catalog & Explanations

    [Fact]
    public async Task Mcp_tools_catalog_lists_all_tools_with_plain_explanations_and_jira_availability()
    {
        var ctx = await IssueTrackingTests.SetupAsync();
        await using var _ = ctx;
        using var repo = await GitTestRepo.CreateAsync();

        var projectId = (await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new { path = repo.Path }, HttpStatusCode.Created))
            .GetProperty("id").GetString()!;

        // Unknown project returns 404.
        await ctx.JsonAsync(HttpMethod.Get, "/api/projects/NOPE/mcp-tools", null, HttpStatusCode.NotFound);

        // Before connecting Jira: all 6 KanbanShift tools are available, all 7 Jira/Confluence tools are listed with available=false.
        var disconnected = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectId}/mcp-tools");
        Assert.False(disconnected.GetProperty("jiraConnected").GetBoolean());

        var ksTools = disconnected.GetProperty("kanbanshift").EnumerateArray().ToList();
        var ksNames = ksTools.Select(t => t.GetProperty("name").GetString()!).ToHashSet(StringComparer.Ordinal);
        foreach (var expected in new[]
                 {
                     AgentMcpHandlers.TicketContextTool,
                     AgentMcpHandlers.PlanTool,
                     AgentMcpHandlers.FindingsTool,
                     AgentMcpHandlers.TestOutputTool,
                     "kanbanshift_search_memory",
                     AgentMcpHandlers.GetSkillTool,
                 })
        {
            Assert.Contains(expected, ksNames);
        }

        Assert.All(ksTools, tool =>
        {
            Assert.True(tool.GetProperty("available").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(tool.GetProperty("readsData").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(tool.GetProperty("scope").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(tool.GetProperty("whenUsed").GetString()));
            Assert.Equal(JsonValueKind.Array, tool.GetProperty("parameters").ValueKind);
        });

        var disconnectedJira = disconnected.GetProperty("jira").EnumerateArray().ToList();
        Assert.Equal(7, disconnectedJira.Count);
        Assert.All(disconnectedJira, tool =>
        {
            Assert.False(tool.GetProperty("available").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(tool.GetProperty("availabilityNote").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(tool.GetProperty("readsData").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(tool.GetProperty("scope").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(tool.GetProperty("whenUsed").GetString()));
        });

        // Connect Jira and trust a project MCP read tool -> Jira tools become available=true and project tool appears with explanation.
        await ctx.ConnectAsync();
        var automationPath = $"/api/projects/{projectId}/automation";
        await ctx.JsonAsync(HttpMethod.Put, automationPath,
            new Rule("mcp", "getBuildStatus", "https://example.invalid/mcp", "BeforeStepStart", "*", "*", 10, 60, false, false, false),
            HttpStatusCode.NoContent);
        var autoState = await ctx.JsonAsync(HttpMethod.Get, automationPath);
        var mcpEntry = autoState.GetProperty("rules").EnumerateArray().Single(r => r.GetProperty("rule").GetProperty("name").GetString() == "getBuildStatus");
        await ctx.JsonAsync(HttpMethod.Post, $"{automationPath}/{mcpEntry.GetProperty("id").GetString()}", new
        {
            action = "trust",
            version = mcpEntry.GetProperty("version").GetInt32(),
            hash = mcpEntry.GetProperty("hash").GetString(),
        }, HttpStatusCode.NoContent);

        var connected = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectId}/mcp-tools");
        Assert.True(connected.GetProperty("jiraConnected").GetBoolean());
        Assert.All(connected.GetProperty("jira").EnumerateArray(), tool => Assert.True(tool.GetProperty("available").GetBoolean()));

        var projectTool = Assert.Single(connected.GetProperty("project").EnumerateArray());
        Assert.Equal("project_getBuildStatus", projectTool.GetProperty("name").GetString());
        Assert.True(projectTool.GetProperty("available").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(projectTool.GetProperty("readsData").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(projectTool.GetProperty("scope").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(projectTool.GetProperty("whenUsed").GetString()));
    }
}
