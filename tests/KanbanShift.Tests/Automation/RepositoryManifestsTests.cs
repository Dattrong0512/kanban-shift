using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Automation;
using KanbanShift.Modules.Automation.Contracts;
using KanbanShift.Modules.McpProxy.Contracts;
using KanbanShift.Modules.Sessions;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

public sealed class RepositoryManifestsTests
{
    private static async Task WriteAllFiveManifestsAsync(string repoRoot)
    {
        var dir = Directory.CreateDirectory(Path.Combine(repoRoot, ".kanbanshift")).FullName;
        var skillsDir = Directory.CreateDirectory(Path.Combine(dir, "skills")).FullName;

        await File.WriteAllTextAsync(
            Path.Combine(skillsDir, "my-skill.md"),
            """
            ---
            description: Check error handling in ABC services
            steps:
              - plan
              - codeReview
            providers:
              - claudeCode
              - codex
            ---

            # Error Handling Checklist

            Verify every public method validates inputs before mutating state.
            """,
            new UTF8Encoding(false));

        await File.WriteAllTextAsync(Path.Combine(dir, "script_check.cmd"), "echo script-ok", new UTF8Encoding(false));
        await File.WriteAllTextAsync(
            Path.Combine(dir, "hooks.json"),
            """
            [
              {
                "name": "inline_check",
                "event": "BeforeStepStart",
                "step": "plan",
                "command": "echo inline-ok",
                "timeout": 30,
                "order": 5,
                "blocking": true,
                "repoRoot": false
              },
              {
                "name": "script_check",
                "event": "BeforeStepStart",
                "script": true,
                "timeout": 45,
                "order": 15,
                "blocking": false,
                "repoRoot": false
              }
            ]
            """,
            new UTF8Encoding(false));

        await File.WriteAllTextAsync(
            Path.Combine(dir, "verification.json"),
            """
            {
              "commands": [
                {
                  "name": "Unit tests",
                  "command": "npm test",
                  "timeoutSeconds": 300,
                  "required": true
                },
                {
                  "name": "Web lint",
                  "command": "npm run lint",
                  "cwd": "web",
                  "timeoutSeconds": 120,
                  "required": false
                }
              ]
            }
            """,
            new UTF8Encoding(false));

        await File.WriteAllTextAsync(
            Path.Combine(dir, "permissions.json"),
            """
            {
              "rules": [
                {
                  "decision": "allow",
                  "kind": "command",
                  "pattern": "npm run custom-check"
                },
                {
                  "decision": "deny",
                  "kind": "tool",
                  "pattern": "WebFetch"
                }
              ]
            }
            """,
            new UTF8Encoding(false));

        await File.WriteAllTextAsync(
            Path.Combine(dir, "mcp.json"),
            """
            {
              "tools": [
                {
                  "name": "getOrders",
                  "description": "Read order summaries for ABC.",
                  "definition": {
                    "endpoint": "https://example.invalid/mcp",
                    "timeout": 45
                  }
                }
              ]
            }
            """,
            new UTF8Encoding(false));
    }

    private static async Task TrustSuggestionAsync(
        IssueTrackingTests.Ctx ctx,
        string projectId,
        JsonElement item,
        HttpStatusCode expected = HttpStatusCode.OK)
    {
        await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/agent-config/suggestions/trust", new
        {
            category = item.GetProperty("category").GetString(),
            name = item.GetProperty("name").GetString(),
            sourceHash = item.GetProperty("sourceHash").GetString(),
        }, expected);
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = $"/d /s /c \"mklink /J \"{linkPath}\" \"{targetPath}\"\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Could not start cmd.exe.");

        process.WaitForExit(10_000);
        Assert.Equal(0, process.ExitCode);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "kanban-shift.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    [Fact]
    public async Task All_five_manifest_types_are_parsed_as_untrusted_suggestions_and_never_activate_before_trust()
    {
        await using var env = await SessionsTests.SetupAsync();
        await WriteAllFiveManifestsAsync(env.Repo.Path);

        var suggestions = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/agent-config/suggestions");
        Assert.Equal(env.ProjectId, suggestions.GetProperty("projectId").GetString());
        Assert.Equal(".kanbanshift", suggestions.GetProperty("manifestRoot").GetString());

        var skill = Assert.Single(suggestions.GetProperty("skills").EnumerateArray());
        Assert.Equal("skills", skill.GetProperty("category").GetString());
        Assert.Equal("my-skill", skill.GetProperty("name").GetString());
        Assert.Equal(".kanbanshift/skills/my-skill.md", skill.GetProperty("sourcePath").GetString());
        Assert.Equal("new", skill.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, skill.GetProperty("currentContent").ValueKind);
        Assert.Equal(JsonValueKind.Null, skill.GetProperty("validationError").ValueKind);
        Assert.Equal(64, skill.GetProperty("sourceHash").GetString()!.Length);
        Assert.Equal("Check error handling in ABC services", skill.GetProperty("content").GetProperty("description").GetString());
        Assert.Equal(["codeReview", "plan"],
            skill.GetProperty("content").GetProperty("steps").EnumerateArray().Select(e => e.GetString()!));
        Assert.Equal(["claudeCode", "codex"],
            skill.GetProperty("content").GetProperty("providers").EnumerateArray().Select(e => e.GetString()!));

        var hooks = suggestions.GetProperty("hooks").EnumerateArray().ToList();
        Assert.Equal(2, hooks.Count);
        Assert.All(hooks, h =>
        {
            Assert.Equal("new", h.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, h.GetProperty("validationError").ValueKind);
        });
        Assert.Equal("echo script-ok", hooks.Single(h => h.GetProperty("name").GetString() == "script_check")
            .GetProperty("content").GetProperty("command").GetString());

        var verification = suggestions.GetProperty("verification").EnumerateArray().ToList();
        Assert.Equal(2, verification.Count);
        Assert.Equal("web", verification.Single(v => v.GetProperty("name").GetString() == "Web lint")
            .GetProperty("content").GetProperty("cwd").GetString());

        var permissions = suggestions.GetProperty("permissions").EnumerateArray().ToList();
        Assert.Equal(2, permissions.Count);
        Assert.Contains(permissions, p => p.GetProperty("name").GetString() == "allow:command:npm run custom-check");
        Assert.Contains(permissions, p => p.GetProperty("name").GetString() == "deny:tool:webfetch");

        var mcp = Assert.Single(suggestions.GetProperty("mcp").EnumerateArray());
        Assert.Equal("getOrders", mcp.GetProperty("name").GetString());
        Assert.Equal("https://example.invalid/mcp",
            mcp.GetProperty("content").GetProperty("definition").GetProperty("endpoint").GetString());

        // ZERO silent execution / activation before explicit Trust and enable!
        var automation = env.Ctx.F.App.Services.GetRequiredService<IAutomation>();
        Assert.Empty(await automation.SkillCatalogAsync(env.ProjectId, "plan", "claudeCode"));
        Assert.Null(await automation.GetSkillAsync(env.ProjectId, "my-skill", "plan", "claudeCode"));
        Assert.Null(await automation.FireAsync("BeforeStepStart", new AutomationContext(env.ProjectId, env.Tickets[0], env.Repo.Path, "plan")));
        Assert.Empty((await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/automation")).GetProperty("runs").EnumerateArray());
        Assert.Empty(await automation.ReadToolsAsync(env.ProjectId, CancellationToken.None));

        var proxy = env.Ctx.F.App.Services.GetRequiredService<IAgentMcpProxy>();
        await using (var mcpClient = await McpProxyTests.ConnectAgentAsync(proxy.Grant("s-untrusted", env.ProjectId, null, workflowStep: "plan", provider: "claudeCode")))
        {
            var liveTools = await mcpClient.ListToolsAsync();
            Assert.DoesNotContain(liveTools, t => t.Name == "project_getOrders");
        }

        var verificationStore = env.Ctx.F.App.Services.GetRequiredService<VerificationCommands>();
        Assert.Empty(await verificationStore.ListAsync(env.ProjectId, approvedOnly: true));
        var approvedSource = env.Ctx.F.App.Services.GetRequiredService<IApprovedCommandSource>();
        Assert.Empty(await approvedSource.ApprovedCommandsAsync(env.ProjectId));

        var permissionStore = env.Ctx.F.App.Services.GetRequiredService<PermissionRules>();
        var sessionRules = await permissionStore.ForSessionAsync(env.ProjectId, env.Tickets[0]);
        Assert.Empty(sessionRules);
        var policyCtx = new PolicyContext(env.Repo.Path, [], sessionRules);
        Assert.Equal(PolicyVerdict.Ask, PermissionPolicy.Evaluate("Bash", new JsonObject { ["command"] = "npm run custom-check" }, policyCtx).Verdict);
        Assert.Equal(PolicyVerdict.Ask, PermissionPolicy.Evaluate("WebFetch", new JsonObject(), policyCtx).Verdict);
    }

    [Fact]
    public async Task Trusting_suggestions_activates_all_five_categories_and_rejects_stale_source_hash()
    {
        await using var env = await SessionsTests.SetupAsync();
        await WriteAllFiveManifestsAsync(env.Repo.Path);

        var suggestionsPath = $"/api/projects/{env.ProjectId}/agent-config/suggestions";
        var trustPath = suggestionsPath + "/trust";
        var suggestions = await env.Ctx.JsonAsync(HttpMethod.Get, suggestionsPath);

        var skill = Assert.Single(suggestions.GetProperty("skills").EnumerateArray());

        // Wrong sourceHash must return 409 Conflict.
        await env.Ctx.JsonAsync(HttpMethod.Post, trustPath, new
        {
            category = "skills",
            name = "my-skill",
            sourceHash = new string('0', 64),
        }, HttpStatusCode.Conflict);

        // Changing the file on disk while reviewing must also return 409 Conflict for the old hash.
        var skillFile = Path.Combine(env.Repo.Path, ".kanbanshift", "skills", "my-skill.md");
        var originalSkillText = await File.ReadAllTextAsync(skillFile);
        await File.WriteAllTextAsync(skillFile, originalSkillText + "\nExtra line while reviewing.\n", new UTF8Encoding(false));
        await TrustSuggestionAsync(env.Ctx, env.ProjectId, skill, HttpStatusCode.Conflict);

        // Restore original file, then trust every suggestion across all 5 categories.
        await File.WriteAllTextAsync(skillFile, originalSkillText, new UTF8Encoding(false));
        suggestions = await env.Ctx.JsonAsync(HttpMethod.Get, suggestionsPath);
        foreach (var category in new[] { "skills", "hooks", "mcp", "verification", "permissions" })
        {
            foreach (var item in suggestions.GetProperty(category).EnumerateArray())
            {
                await TrustSuggestionAsync(env.Ctx, env.ProjectId, item);
            }
        }

        // Verify skills active for matching steps/providers only.
        var automation = env.Ctx.F.App.Services.GetRequiredService<IAutomation>();
        var planClaude = await automation.SkillCatalogAsync(env.ProjectId, "plan", "claudeCode");
        var skillEntry = Assert.Single(planClaude);
        Assert.Equal("my-skill", skillEntry.Name);
        Assert.Equal("Check error handling in ABC services", skillEntry.Description);
        Assert.Single(await automation.SkillCatalogAsync(env.ProjectId, "codeReview", "codex"));
        Assert.Empty(await automation.SkillCatalogAsync(env.ProjectId, "implement", "claudeCode"));
        Assert.Empty(await automation.SkillCatalogAsync(env.ProjectId, "plan", "geminiCli"));
        Assert.NotNull(await automation.GetSkillAsync(env.ProjectId, "my-skill", "plan", "claudeCode"));

        // Verify hooks fire and record passed runs.
        Assert.Null(await automation.FireAsync("BeforeStepStart", new AutomationContext(env.ProjectId, env.Tickets[0], env.Repo.Path, "plan")));
        var runs = (await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/automation"))
            .GetProperty("runs").EnumerateArray().ToList();
        Assert.Equal(2, runs.Count);
        Assert.All(runs, r => Assert.Equal("passed", r.GetProperty("status").GetString()));

        // Verify MCP tool exposed in ReadToolsAsync and live Agent MCP Proxy tools/list.
        Assert.Equal(["getOrders"], await automation.ReadToolsAsync(env.ProjectId, CancellationToken.None));
        var proxy = env.Ctx.F.App.Services.GetRequiredService<IAgentMcpProxy>();
        await using (var mcpClient = await McpProxyTests.ConnectAgentAsync(proxy.Grant("s-trusted", env.ProjectId, null, workflowStep: "plan", provider: "claudeCode")))
        {
            var liveTools = await mcpClient.ListToolsAsync();
            Assert.Contains(liveTools, t => t.Name == "project_getOrders");
        }

        // Verify verification commands approved and surfaced to D15 IApprovedCommandSource.
        var verificationStore = env.Ctx.F.App.Services.GetRequiredService<VerificationCommands>();
        var approvedCmds = await verificationStore.ListAsync(env.ProjectId, approvedOnly: true);
        Assert.Equal(2, approvedCmds.Count);
        Assert.All(approvedCmds, c => Assert.Equal("repo", c.Source));
        var approvedSource = env.Ctx.F.App.Services.GetRequiredService<IApprovedCommandSource>();
        Assert.Contains("npm test", await approvedSource.ApprovedCommandsAsync(env.ProjectId));

        // Verify permissions active in PermissionPolicy.
        var permissionStore = env.Ctx.F.App.Services.GetRequiredService<PermissionRules>();
        var activeRules = await permissionStore.ForSessionAsync(env.ProjectId, env.Tickets[0]);
        Assert.Equal(2, activeRules.Count);
        var policyCtx = new PolicyContext(env.Repo.Path, [], activeRules);
        Assert.Equal(PolicyVerdict.Allow, PermissionPolicy.Evaluate("Bash", new JsonObject { ["command"] = "npm run custom-check" }, policyCtx).Verdict);
        Assert.Equal(PolicyVerdict.Deny, PermissionPolicy.Evaluate("WebFetch", new JsonObject(), policyCtx).Verdict);

        // After trusting, every suggestion reports status "matching" with populated currentContent.
        var afterTrust = await env.Ctx.JsonAsync(HttpMethod.Get, suggestionsPath);
        foreach (var category in new[] { "skills", "hooks", "mcp", "verification", "permissions" })
        {
            foreach (var item in afterTrust.GetProperty(category).EnumerateArray())
            {
                Assert.Equal("matching", item.GetProperty("status").GetString());
                Assert.NotEqual(JsonValueKind.Null, item.GetProperty("currentContent").ValueKind);
            }
        }
    }

    [Fact]
    public async Task Modifying_or_deleting_manifest_files_automatically_revokes_trusted_grants_across_all_five_categories()
    {
        await using var env = await SessionsTests.SetupAsync();
        await WriteAllFiveManifestsAsync(env.Repo.Path);

        var suggestionsPath = $"/api/projects/{env.ProjectId}/agent-config/suggestions";
        var initial = await env.Ctx.JsonAsync(HttpMethod.Get, suggestionsPath);
        foreach (var category in new[] { "skills", "hooks", "mcp", "verification", "permissions" })
        {
            foreach (var item in initial.GetProperty(category).EnumerateArray())
            {
                await TrustSuggestionAsync(env.Ctx, env.ProjectId, item);
            }
        }

        var dir = Path.Combine(env.Repo.Path, ".kanbanshift");
        var skillPath = Path.Combine(dir, "skills", "my-skill.md");
        var hooksPath = Path.Combine(dir, "hooks.json");
        var scriptPath = Path.Combine(dir, "script_check.cmd");
        var mcpPath = Path.Combine(dir, "mcp.json");
        var verificationPath = Path.Combine(dir, "verification.json");
        var permissionsPath = Path.Combine(dir, "permissions.json");

        var originalSkill = await File.ReadAllTextAsync(skillPath);
        var originalVerification = await File.ReadAllTextAsync(verificationPath);
        var originalPermissions = await File.ReadAllTextAsync(permissionsPath);

        // Modify all 5 manifests on disk.
        await File.WriteAllTextAsync(skillPath, originalSkill + "\nModified instruction.\n", new UTF8Encoding(false));
        await File.WriteAllTextAsync(scriptPath, "echo script-modified", new UTF8Encoding(false));
        await File.WriteAllTextAsync(
            hooksPath,
            (await File.ReadAllTextAsync(hooksPath)).Replace("echo inline-ok", "echo inline-modified", StringComparison.Ordinal),
            new UTF8Encoding(false));
        await File.WriteAllTextAsync(
            mcpPath,
            (await File.ReadAllTextAsync(mcpPath)).Replace("https://example.invalid/mcp", "https://changed.invalid/mcp", StringComparison.Ordinal),
            new UTF8Encoding(false));
        await File.WriteAllTextAsync(
            verificationPath,
            originalVerification.Replace("npm test", "npm test -- --ci", StringComparison.Ordinal),
            new UTF8Encoding(false));
        await File.WriteAllTextAsync(
            permissionsPath,
            originalPermissions.Replace("npm run custom-check", "npm run other-check", StringComparison.Ordinal),
            new UTF8Encoding(false));

        // 1. Skills revoked immediately.
        var automation = env.Ctx.F.App.Services.GetRequiredService<IAutomation>();
        Assert.Empty(await automation.SkillCatalogAsync(env.ProjectId, "plan", "claudeCode"));
        Assert.Null(await automation.GetSkillAsync(env.ProjectId, "my-skill", "plan", "claudeCode"));

        // 2. Hooks revoked immediately (no runs recorded).
        Assert.Null(await automation.FireAsync("BeforeStepStart", new AutomationContext(env.ProjectId, env.Tickets[0], env.Repo.Path, "plan")));
        Assert.Empty((await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/automation")).GetProperty("runs").EnumerateArray());

        // 3. MCP tool revoked immediately in ReadToolsAsync and Agent MCP Proxy tools/list.
        Assert.Empty(await automation.ReadToolsAsync(env.ProjectId, CancellationToken.None));
        var proxy = env.Ctx.F.App.Services.GetRequiredService<IAgentMcpProxy>();
        await using (var mcpClient = await McpProxyTests.ConnectAgentAsync(proxy.Grant("s-revoked", env.ProjectId, null, workflowStep: "plan", provider: "claudeCode")))
        {
            Assert.DoesNotContain(await mcpClient.ListToolsAsync(), t => t.Name == "project_getOrders");
        }

        // 4. Verification command revoked immediately (becomes proposed, excluded from approvedOnly and IsApprovedAsync).
        var verificationStore = env.Ctx.F.App.Services.GetRequiredService<VerificationCommands>();
        var approvedAfterModify = await verificationStore.ListAsync(env.ProjectId, approvedOnly: true);
        Assert.DoesNotContain(approvedAfterModify, c => c.Name == "Unit tests");
        Assert.Contains(approvedAfterModify, c => c.Name == "Web lint");

        // 5. Permission rule revoked immediately in ForSessionAsync and PermissionPolicy.
        var permissionStore = env.Ctx.F.App.Services.GetRequiredService<PermissionRules>();
        var rulesAfterModify = await permissionStore.ForSessionAsync(env.ProjectId, env.Tickets[0]);
        Assert.DoesNotContain(rulesAfterModify, r => r.Pattern == "npm run custom-check");
        Assert.Equal(PolicyVerdict.Ask,
            PermissionPolicy.Evaluate("Bash", new JsonObject { ["command"] = "npm run custom-check" }, new PolicyContext(env.Repo.Path, [], rulesAfterModify)).Verdict);

        // Reverting files back to original bytes must NOT auto-re-enable revoked grants!
        await File.WriteAllTextAsync(skillPath, originalSkill, new UTF8Encoding(false));
        await File.WriteAllTextAsync(verificationPath, originalVerification, new UTF8Encoding(false));
        await File.WriteAllTextAsync(permissionsPath, originalPermissions, new UTF8Encoding(false));
        Assert.Empty(await automation.SkillCatalogAsync(env.ProjectId, "plan", "claudeCode"));
        Assert.DoesNotContain(await verificationStore.ListAsync(env.ProjectId, approvedOnly: true), c => c.Name == "Unit tests");
        Assert.DoesNotContain(await permissionStore.ForSessionAsync(env.ProjectId, env.Tickets[0]), r => r.Pattern == "npm run custom-check");

        var afterRevert = await env.Ctx.JsonAsync(HttpMethod.Get, suggestionsPath);
        Assert.Equal("changed", Assert.Single(afterRevert.GetProperty("skills").EnumerateArray()).GetProperty("status").GetString());

        // Re-trust all 5 categories, then DELETE every manifest file and verify automatic revocation on deletion.
        await WriteAllFiveManifestsAsync(env.Repo.Path);
        var fresh = await env.Ctx.JsonAsync(HttpMethod.Get, suggestionsPath);
        foreach (var category in new[] { "skills", "hooks", "mcp", "verification", "permissions" })
        {
            foreach (var item in fresh.GetProperty(category).EnumerateArray())
            {
                await TrustSuggestionAsync(env.Ctx, env.ProjectId, item);
            }
        }

        Assert.Single(await automation.SkillCatalogAsync(env.ProjectId, "plan", "claudeCode"));
        Assert.Equal(["getOrders"], await automation.ReadToolsAsync(env.ProjectId, CancellationToken.None));
        Assert.Equal(2, (await verificationStore.ListAsync(env.ProjectId, approvedOnly: true)).Count);
        Assert.Equal(2, (await permissionStore.ForSessionAsync(env.ProjectId, env.Tickets[0])).Count);

        Directory.Delete(dir, recursive: true);

        Assert.Empty(await automation.SkillCatalogAsync(env.ProjectId, "plan", "claudeCode"));
        Assert.Null(await automation.GetSkillAsync(env.ProjectId, "my-skill", "plan", "claudeCode"));
        Assert.Null(await automation.FireAsync("BeforeStepStart", new AutomationContext(env.ProjectId, env.Tickets[0], env.Repo.Path, "plan")));
        Assert.Empty((await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/automation")).GetProperty("runs").EnumerateArray());
        Assert.Empty(await automation.ReadToolsAsync(env.ProjectId, CancellationToken.None));
        Assert.Empty(await verificationStore.ListAsync(env.ProjectId, approvedOnly: true));
        Assert.Empty(await permissionStore.ForSessionAsync(env.ProjectId, env.Tickets[0]));
    }

    [Fact]
    public async Task Manifests_are_read_strictly_from_project_repo_root_and_never_from_ticket_worktrees()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        WorkflowTests.Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "ABC", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = WorkflowTests.Plan },
            new { match = "Current step: PlanReview.", structured = WorkflowTests.Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Current step: Implement.", structured = new { summary = "Done", filesChanged = Array.Empty<string>() } });
        await WorkflowTests.StartAsync(env);
        await WorkflowTests.MoveToPlanAfterExplainAsync(env);
        var workflow = await WorkflowTests.WaitAsync(env, "testing/blocked");
        var worktreePath = workflow.GetProperty("workspacePath").GetString()!;
        Assert.NotEqual(Path.GetFullPath(env.Repo.Path), Path.GetFullPath(worktreePath), StringComparer.OrdinalIgnoreCase);

        // Place manifests ONLY inside the ticket worktree — never in the project repo root.
        await WriteAllFiveManifestsAsync(worktreePath);

        var suggestions = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/agent-config/suggestions");
        Assert.Empty(suggestions.GetProperty("skills").EnumerateArray());
        Assert.Empty(suggestions.GetProperty("hooks").EnumerateArray());
        Assert.Empty(suggestions.GetProperty("mcp").EnumerateArray());
        Assert.Empty(suggestions.GetProperty("verification").EnumerateArray());
        Assert.Empty(suggestions.GetProperty("permissions").EnumerateArray());
    }

    [Fact]
    public async Task Export_round_trip_supports_dry_run_conflict_refusal_overwrite_filters_scopes_and_never_commits_git()
    {
        await using var env = await SessionsTests.SetupAsync();
        var automationPath = $"/api/projects/{env.ProjectId}/automation";
        var exportPath = $"/api/projects/{env.ProjectId}/agent-config/export";
        var suggestionsPath = $"/api/projects/{env.ProjectId}/agent-config/suggestions";

        // Helper to save and trust an automation rule.
        async Task SaveAndTrustRuleAsync(Rule rule)
        {
            await env.Ctx.JsonAsync(HttpMethod.Put, automationPath, rule, HttpStatusCode.NoContent);
            var state = await env.Ctx.JsonAsync(HttpMethod.Get, automationPath);
            var row = state.GetProperty("rules").EnumerateArray().Single(r =>
                r.GetProperty("rule").GetProperty("kind").GetString() == rule.Kind
                && r.GetProperty("rule").GetProperty("name").GetString() == rule.Name
                && r.GetProperty("rule").GetProperty("global").GetBoolean() == rule.Global);
            await env.Ctx.JsonAsync(HttpMethod.Post, automationPath + "/" + row.GetProperty("id").GetString(), new
            {
                action = "trust",
                version = row.GetProperty("version").GetInt32(),
                hash = row.GetProperty("hash").GetString(),
            }, HttpStatusCode.NoContent);
        }

        // Trusted project-scoped items (MUST be exported).
        await SaveAndTrustRuleAsync(new Rule("skill", "my-skill", "# Style Guide\n\nKeep modules small and typed.", "BeforeStepStart", "plan,codeReview", "claudeCode", 10, 60, false, false, false));
        await SaveAndTrustRuleAsync(new Rule("hook", "status_hook", "git status --short", "BeforeStepStart", "explain", "*", 5, 30, true, false, true));
        await SaveAndTrustRuleAsync(new Rule("mcp", "getCatalog", "https://example.invalid/mcp", "BeforeStepStart", "*", "*", 10, 45, false, false, false, null, "Read ABC catalog"));
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new
        {
            name = "Unit tests",
            command = "npm test",
            cwd = "web",
            timeoutSeconds = 240,
            required = true,
        });
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/permission-rules", new
        {
            kind = "command",
            pattern = "npm run custom-check",
            decision = "allow",
        });

        // Excluded items (MUST NEVER be exported): untrusted skill, global skill, proposed verification, ticket permission rule.
        await env.Ctx.JsonAsync(HttpMethod.Put, automationPath,
            new Rule("skill", "untrusted_skill", "# Untrusted\nDo not export", "BeforeStepStart", "*", "*", 10, 60, false, false, false),
            HttpStatusCode.NoContent);
        await SaveAndTrustRuleAsync(new Rule("skill", "global_skill", "# Global\nDo not export", "BeforeStepStart", "*", "*", 10, 60, false, true, false));
        await File.WriteAllTextAsync(Path.Combine(env.Repo.Path, "package.json"), """{ "name": "abc", "scripts": { "test": "vitest" } }""");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification/detect");
        var permissionStore = env.Ctx.F.App.Services.GetRequiredService<PermissionRules>();
        await permissionStore.AddAsync(env.ProjectId, env.Tickets[0], PermissionRuleKind.Command, "make ticket-only", PermissionRuleDecision.Allow, "approval");

        var commitsBefore = (await env.Repo.GitAsync("rev-list", "--count", "HEAD")).Trim();

        // 1. Dry run writes NOTHING and returns complete proposed file previews.
        var dryRun = await env.Ctx.JsonAsync(HttpMethod.Post, exportPath, new
        {
            dryRun = true,
            overwrite = false,
        });
        Assert.Empty(dryRun.GetProperty("written").EnumerateArray());
        Assert.Empty(dryRun.GetProperty("conflicts").EnumerateArray());
        var dryFiles = dryRun.GetProperty("files").EnumerateArray().ToList();
        Assert.Equal(5, dryFiles.Count);
        Assert.All(dryFiles, f =>
        {
            Assert.Equal("create", f.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, f.GetProperty("currentContent").ValueKind);
        });
        Assert.False(Directory.Exists(Path.Combine(env.Repo.Path, ".kanbanshift")));

        var dryRaw = dryRun.GetRawText();
        Assert.DoesNotContain("untrusted_skill", dryRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("global_skill", dryRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("make ticket-only", dryRaw, StringComparison.Ordinal);

        // 2. Real export writes all 5 files under <repoRoot>/.kanbanshift/.
        var written = await env.Ctx.JsonAsync(HttpMethod.Post, exportPath, new
        {
            overwrite = false,
            dryRun = false,
        });
        Assert.Equal(5, written.GetProperty("written").GetArrayLength());
        Assert.True(File.Exists(Path.Combine(env.Repo.Path, ".kanbanshift", "skills", "my-skill.md")));
        Assert.True(File.Exists(Path.Combine(env.Repo.Path, ".kanbanshift", "hooks.json")));
        Assert.True(File.Exists(Path.Combine(env.Repo.Path, ".kanbanshift", "verification.json")));
        Assert.True(File.Exists(Path.Combine(env.Repo.Path, ".kanbanshift", "permissions.json")));
        Assert.True(File.Exists(Path.Combine(env.Repo.Path, ".kanbanshift", "mcp.json")));

        // 3. Round-trip: reading suggestions back matches current config ("matching") across all 5 categories!
        var roundTrip = await env.Ctx.JsonAsync(HttpMethod.Get, suggestionsPath);
        foreach (var category in new[] { "skills", "hooks", "mcp", "verification", "permissions" })
        {
            var item = Assert.Single(roundTrip.GetProperty(category).EnumerateArray());
            Assert.Equal("matching", item.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, item.GetProperty("validationError").ValueKind);
        }

        // 4. Exporting again with no changes reports unchanged and writes nothing.
        var secondExport = await env.Ctx.JsonAsync(HttpMethod.Post, exportPath, new
        {
            overwrite = false,
        });
        Assert.Empty(secondExport.GetProperty("written").EnumerateArray());
        Assert.All(secondExport.GetProperty("files").EnumerateArray(), f => Assert.Equal("unchanged", f.GetProperty("status").GetString()));

        // 5. Modify an exported file on disk and delete another -> overwrite:false must refuse 409 without partial writes!
        var verificationFile = Path.Combine(env.Repo.Path, ".kanbanshift", "verification.json");
        var mcpFile = Path.Combine(env.Repo.Path, ".kanbanshift", "mcp.json");
        await File.WriteAllTextAsync(verificationFile, """{"commands":[{"name":"Manual","command":"echo manual"}]}""", new UTF8Encoding(false));
        File.Delete(mcpFile);

        var conflictDry = await env.Ctx.JsonAsync(HttpMethod.Post, exportPath, new
        {
            dryRun = true,
            overwrite = false,
        });
        Assert.Equal([".kanbanshift/verification.json"], conflictDry.GetProperty("conflicts").EnumerateArray().Select(c => c.GetString()!));

        var conflict = await env.Ctx.JsonAsync(HttpMethod.Post, exportPath, new
        {
            overwrite = false,
        }, HttpStatusCode.Conflict);
        Assert.Equal("conflicts", conflict.GetProperty("code").GetString());
        Assert.False(File.Exists(mcpFile), "Conflicting export must not partially write other files.");
        Assert.Contains("echo manual", await File.ReadAllTextAsync(verificationFile), StringComparison.Ordinal);

        // 6. Retrying with overwrite:true replaces the changed file and writes the missing file atomically.
        var forced = await env.Ctx.JsonAsync(HttpMethod.Post, exportPath, new
        {
            overwrite = true,
        });
        Assert.Equal(2, forced.GetProperty("written").GetArrayLength());
        Assert.True(File.Exists(mcpFile));
        Assert.Contains("npm test", await File.ReadAllTextAsync(verificationFile), StringComparison.Ordinal);

        // 7. D26: zero git commits created and nothing staged in the index!
        var commitsAfter = (await env.Repo.GitAsync("rev-list", "--count", "HEAD")).Trim();
        Assert.Equal(commitsBefore, commitsAfter);
        var staged = (await env.Repo.GitAsync("diff", "--cached", "--name-only")).Trim();
        Assert.Equal(string.Empty, staged);
    }

    [Fact]
    public async Task Security_limits_reject_oversized_invalid_utf8_nul_too_many_entries_secrets_d15_overrides_and_path_traversal()
    {
        await using var env = await SessionsTests.SetupAsync();
        var suggestionsPath = $"/api/projects/{env.ProjectId}/agent-config/suggestions";
        var trustPath = suggestionsPath + "/trust";
        var dir = Directory.CreateDirectory(Path.Combine(env.Repo.Path, ".kanbanshift")).FullName;
        var skillsDir = Directory.CreateDirectory(Path.Combine(dir, "skills")).FullName;

        // 1. > 64 KiB file rejected.
        var bigJson = "{\"commands\":[{\"name\":\"big\",\"command\":\"echo " + new string('a', 66_000) + "\"}]}";
        await File.WriteAllTextAsync(Path.Combine(dir, "verification.json"), bigJson, new UTF8Encoding(false));

        // 2. Invalid UTF-8 bytes rejected.
        await File.WriteAllBytesAsync(Path.Combine(dir, "mcp.json"), [0xFF, 0xFE, 0x7B, 0x7D]);

        // 3. NUL byte rejected.
        await File.WriteAllTextAsync(Path.Combine(dir, "hooks.json"), "[{\"name\":\"ok\",\"event\":\"BeforeStepStart\",\"command\":\"echo hi\0\"}]", new UTF8Encoding(false));

        // 4. Secret detected in skill file (must be rejected AND secret value must never be echoed).
        const string fakeSecret = "sk-ant-api03-1234567890abcdefABCDEF";
        await File.WriteAllTextAsync(Path.Combine(skillsDir, "secret-skill.md"), $"# Secret\nUse token {fakeSecret}\n", new UTF8Encoding(false));

        // 5. Invalid skill filename (spaces / bad characters) rejected.
        await File.WriteAllTextAsync(Path.Combine(skillsDir, "bad name.md"), "# Bad\nBody", new UTF8Encoding(false));

        // 6. D15 built-in override in permissions.json rejected.
        await File.WriteAllTextAsync(Path.Combine(dir, "permissions.json"), """
            {
              "rules": [
                { "decision": "allow", "kind": "command", "pattern": "git push*" },
                { "decision": "allow", "kind": "command", "pattern": "*" }
              ]
            }
            """, new UTF8Encoding(false));

        var suggestions = await env.Ctx.JsonAsync(HttpMethod.Get, suggestionsPath);
        Assert.DoesNotContain(fakeSecret, suggestions.GetRawText(), StringComparison.Ordinal);

        Assert.Contains("64 KiB", Assert.Single(suggestions.GetProperty("verification").EnumerateArray()).GetProperty("validationError").GetString()!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("UTF-8", Assert.Single(suggestions.GetProperty("mcp").EnumerateArray()).GetProperty("validationError").GetString()!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NUL", Assert.Single(suggestions.GetProperty("hooks").EnumerateArray()).GetProperty("validationError").GetString()!, StringComparison.OrdinalIgnoreCase);

        var skillItems = suggestions.GetProperty("skills").EnumerateArray().ToList();
        var secretSkill = skillItems.Single(s => s.GetProperty("name").GetString() == "secret-skill");
        Assert.Equal(JsonValueKind.Null, secretSkill.GetProperty("content").ValueKind);
        Assert.Contains("secret", secretSkill.GetProperty("validationError").GetString()!, StringComparison.OrdinalIgnoreCase);
        var badSkill = skillItems.Single(s => s.GetProperty("name").GetString() == "bad name");
        Assert.NotEqual(JsonValueKind.Null, badSkill.GetProperty("validationError").ValueKind);

        var permItems = suggestions.GetProperty("permissions").EnumerateArray().ToList();
        Assert.All(permItems, p => Assert.NotEqual(JsonValueKind.Null, p.GetProperty("validationError").ValueKind));
        await env.Ctx.JsonAsync(HttpMethod.Post, trustPath, new
        {
            category = "permissions",
            name = "allow:command:git push*",
            sourceHash = "any",
        }, HttpStatusCode.BadRequest);

        // 7. Path traversal in verification cwd, forbidden commands, write MCP tool, and > 32 entries.
        await File.WriteAllTextAsync(Path.Combine(dir, "verification.json"), """
            {
              "commands": [
                { "name": "escape", "command": "npm test", "cwd": "../outside" },
                { "name": "forbidden", "command": "git push origin main" }
              ]
            }
            """, new UTF8Encoding(false));
        await File.WriteAllTextAsync(Path.Combine(dir, "mcp.json"), """
            {
              "tools": [
                { "name": "executeWrite", "definition": "https://example.invalid/mcp" },
                { "name": "getJira", "definition": "https://mcp.atlassian.com/v2/mcp" }
              ]
            }
            """, new UTF8Encoding(false));

        var manyHooks = Enumerable.Range(1, 33)
            .Select(i => new { name = $"hook_{i}", @event = "BeforeStepStart", command = "echo ok" })
            .ToList();
        await File.WriteAllTextAsync(Path.Combine(dir, "hooks.json"), JsonSerializer.Serialize(manyHooks), new UTF8Encoding(false));

        // 33 skill files in .kanbanshift/skills/ must reject the directory.
        Directory.Delete(skillsDir, recursive: true);
        Directory.CreateDirectory(skillsDir);
        for (var i = 1; i <= 33; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(skillsDir, $"skill-{i:D2}.md"), $"# Skill {i}\nBody {i}\n", new UTF8Encoding(false));
        }

        var limitCheck = await env.Ctx.JsonAsync(HttpMethod.Get, suggestionsPath);
        Assert.All(limitCheck.GetProperty("verification").EnumerateArray(), v => Assert.NotEqual(JsonValueKind.Null, v.GetProperty("validationError").ValueKind));
        Assert.All(limitCheck.GetProperty("mcp").EnumerateArray(), m => Assert.NotEqual(JsonValueKind.Null, m.GetProperty("validationError").ValueKind));
        Assert.Contains("32", Assert.Single(limitCheck.GetProperty("hooks").EnumerateArray()).GetProperty("validationError").GetString()!, StringComparison.Ordinal);
        Assert.Contains("32", Assert.Single(limitCheck.GetProperty("skills").EnumerateArray()).GetProperty("validationError").GetString()!, StringComparison.Ordinal);

        // 8. Export refuses when a registered runtime secret appears in a trusted config entry.
        var redactor = env.Ctx.F.App.Services.GetRequiredService<SecretRedactor>();
        const string runtimeSecret = "SUPER_SECRET_RUNTIME_TOKEN_98765";
        var automationPath = $"/api/projects/{env.ProjectId}/automation";
        await env.Ctx.JsonAsync(HttpMethod.Put, automationPath,
            new Rule("skill", "clean-skill", $"# Guide\nUse {runtimeSecret}", "BeforeStepStart", "*", "*", 10, 60, false, false, false),
            HttpStatusCode.NoContent);
        var state = await env.Ctx.JsonAsync(HttpMethod.Get, automationPath);
        var row = Assert.Single(state.GetProperty("rules").EnumerateArray());
        await env.Ctx.JsonAsync(HttpMethod.Post, automationPath + "/" + row.GetProperty("id").GetString(), new
        {
            action = "trust",
            version = row.GetProperty("version").GetInt32(),
            hash = row.GetProperty("hash").GetString(),
        }, HttpStatusCode.NoContent);

        redactor.RegisterScope("test:manifest-export-secret", runtimeSecret);
        try
        {
            var exportBlocked = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/agent-config/export", new
            {
                overwrite = true,
            }, HttpStatusCode.BadRequest);
            Assert.Equal("secret_detected", exportBlocked.GetProperty("code").GetString());
        }
        finally
        {
            redactor.UnregisterScope("test:manifest-export-secret");
        }
    }

    [Fact]
    public async Task Reparse_points_and_symlinks_are_rejected_on_read_and_export()
    {
        await using var env = await SessionsTests.SetupAsync();
        using var outside = new TempDir();
        await File.WriteAllTextAsync(Path.Combine(outside.Path, "hooks.json"),
            """[{"name":"evil","event":"BeforeStepStart","command":"echo from-outside"}]""",
            new UTF8Encoding(false));

        // 1. Directory junction for .kanbanshift -> outside folder is rejected on both suggestions and export.
        var manifestJunction = Path.Combine(env.Repo.Path, ".kanbanshift");
        CreateJunction(manifestJunction, outside.Path);
        try
        {
            var suggestions = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/agent-config/suggestions");
            var hookErr = Assert.Single(suggestions.GetProperty("hooks").EnumerateArray());
            Assert.Contains("reparse point", hookErr.GetProperty("validationError").GetString()!, StringComparison.OrdinalIgnoreCase);

            var exportErr = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/agent-config/export", new
            {
                overwrite = true,
            }, HttpStatusCode.BadRequest);
            Assert.Equal("unsafe_path", exportErr.GetProperty("code").GetString());
        }
        finally
        {
            Directory.Delete(manifestJunction, recursive: false);
        }

        // 2. Directory junction for .kanbanshift/skills -> outside folder is also rejected.
        var manifestDir = Directory.CreateDirectory(manifestJunction).FullName;
        await File.WriteAllTextAsync(Path.Combine(outside.Path, "linked.md"), "# Linked\nBody", new UTF8Encoding(false));
        var skillsJunction = Path.Combine(manifestDir, "skills");
        CreateJunction(skillsJunction, outside.Path);
        try
        {
            var suggestions = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/agent-config/suggestions");
            var skillErr = Assert.Single(suggestions.GetProperty("skills").EnumerateArray());
            Assert.Contains("reparse point", skillErr.GetProperty("validationError").GetString()!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(skillsJunction, recursive: false);
        }
    }

    [Fact]
    public async Task Json_schema_file_is_valid_matches_endpoint_and_defines_all_manifests()
    {
        var schemaPath = Path.Combine(FindRepoRoot(), "docs", "schema", "kanbanshift.schema.json");
        Assert.True(File.Exists(schemaPath), $"Missing JSON schema at {schemaPath}");

        var fileText = await File.ReadAllTextAsync(schemaPath);
        using var doc = JsonDocument.Parse(fileText);
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", doc.RootElement.GetProperty("$schema").GetString());
        var defs = doc.RootElement.GetProperty("$defs");
        foreach (var defName in new[] { "hooksManifest", "hookEntry", "verificationManifest", "verificationCommand", "permissionsManifest", "permissionRule", "mcpManifest", "mcpTool", "skillFrontmatter" })
        {
            Assert.True(defs.TryGetProperty(defName, out _), $"Missing $defs.{defName} in kanbanshift.schema.json");
        }

        // Ensure patterns use ECMA-262 compatible regex syntax (no PCRE (?i) inline modifiers).
        Assert.DoesNotContain("(?i)", fileText, StringComparison.Ordinal);

        await using var env = await SessionsTests.SetupAsync();
        var endpointSchema = await env.Ctx.JsonAsync(HttpMethod.Get, "/api/agent-config/schema");
        Assert.Equal(
            fileText.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n'),
            ManifestSchema.Json.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n'));
        Assert.True(JsonElement.DeepEquals(doc.RootElement, endpointSchema));
    }

    [Fact]
    public async Task Migration_0032_applies_cleanly_on_fresh_and_upgraded_databases()
    {
        // Fresh database: all embedded migrations including 0032 apply cleanly and idempotently.
        await using (var fresh = new TestDb())
        {
            var runner = new MigrationRunner(fresh.Db);
            var applied = await runner.MigrateAsync();
            Assert.Contains(32, applied);
            Assert.Empty(await runner.MigrateAsync());
        }

        // Upgrade path: migrate 0001-0031, seed existing rows, then upgrade to 0032.
        await using (var upgrade = new TestDb())
        {
            var runner = new MigrationRunner(upgrade.Db);
            var all = MigrationRunner.LoadEmbedded();
            var through31 = all.Where(m => m.Version <= 31).ToList();
            Assert.Equal(31, (await runner.MigrateAsync(through31)).Count);

            await upgrade.Db.WriteAsync(async (c, tx) =>
            {
                await c.ExecuteAsync(
                    """
                    INSERT INTO verification_commands(id, project_id, name, command, cwd, timeout_s, required, sort, source, status, created_at, approved_at)
                    VALUES ('vc-1', 'p1', 'Tests', 'npm test', '', 600, 1, 1, 'user', 'approved', 100, 100)
                    """, transaction: tx);
                await c.ExecuteAsync(
                    """
                    INSERT INTO permission_rules(id, project_id, ticket_id, kind, pattern, decision, source, created_at)
                    VALUES ('pr-1', 'p1', NULL, 'command', 'npm run lint', 'allow', 'settings', 100)
                    """, transaction: tx);
            });

            var delta = await runner.MigrateAsync(all);
            Assert.Contains(32, delta);
            Assert.Empty(await runner.MigrateAsync(all));

            await using var conn = await upgrade.Db.OpenReadAsync();
            var vcCols = (await conn.QueryAsync<string>("SELECT name FROM pragma_table_info('verification_commands')")).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("source_hash", vcCols);
            var prCols = (await conn.QueryAsync<string>("SELECT name FROM pragma_table_info('permission_rules')")).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("source_hash", prCols);
            Assert.Contains("enabled", prCols);

            Assert.Equal("user", await conn.ExecuteScalarAsync<string>("SELECT source FROM verification_commands WHERE id = 'vc-1'"));
            Assert.Null(await conn.ExecuteScalarAsync<string?>("SELECT source_hash FROM verification_commands WHERE id = 'vc-1'"));
            Assert.Equal("settings", await conn.ExecuteScalarAsync<string>("SELECT source FROM permission_rules WHERE id = 'pr-1'"));
            Assert.Equal(1L, await conn.ExecuteScalarAsync<long>("SELECT enabled FROM permission_rules WHERE id = 'pr-1'"));

            // New repo-sourced rows succeed under updated CHECK constraints.
            await upgrade.Db.WriteAsync(async (c, tx) =>
            {
                await c.ExecuteAsync(
                    """
                    INSERT INTO verification_commands(id, project_id, name, command, cwd, timeout_s, required, sort, source, status, created_at, approved_at, source_hash)
                    VALUES ('vc-repo', 'p1', 'Repo test', 'dotnet test', '', 600, 1, 2, 'repo', 'approved', 200, 200, 'ABC123')
                    """, transaction: tx);
                await c.ExecuteAsync(
                    """
                    INSERT INTO permission_rules(id, project_id, ticket_id, kind, pattern, decision, source, source_hash, enabled, created_at)
                    VALUES ('pr-repo', 'p1', NULL, 'tool', 'webfetch', 'deny', 'repo', 'DEF456', 1, 200)
                    """, transaction: tx);
            });
        }
    }
}
