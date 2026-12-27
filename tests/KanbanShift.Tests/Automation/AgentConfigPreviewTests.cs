using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Automation;
using KanbanShift.Modules.Automation.Contracts;
using KanbanShift.Modules.McpProxy;
using KanbanShift.Modules.McpProxy.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

public sealed class AgentConfigPreviewTests
{
    private static Rule SkillRule(string name, string body, string step = "*", string provider = "*", int order = 10, bool global = false) =>
        new("skill", name, body, "BeforeStepStart", step, provider, order, 60, false, global, false);

    private static Rule HookRule(string name, string body, string evt = "BeforeStepStart", string step = "*", int order = 10, bool blocking = false, bool global = false) =>
        new("hook", name, body, evt, step, "*", order, 5, blocking, global, false);

    private static Rule McpRule(string name, string endpoint = "https://example.invalid/mcp") =>
        new("mcp", name, endpoint, "BeforeStepStart", "*", "*", 10, 60, false, false, false);

    private static async Task SaveAndTrustAsync(IssueTrackingTests.Ctx ctx, string automationPath, Rule rule)
    {
        await ctx.JsonAsync(HttpMethod.Put, automationPath, rule, HttpStatusCode.NoContent);
        var state = await ctx.JsonAsync(HttpMethod.Get, automationPath);
        var row = state.GetProperty("rules").EnumerateArray().Single(r =>
            r.GetProperty("rule").GetProperty("kind").GetString() == rule.Kind
            && r.GetProperty("rule").GetProperty("name").GetString() == rule.Name
            && r.GetProperty("rule").GetProperty("global").GetBoolean() == rule.Global);
        await ctx.JsonAsync(HttpMethod.Post, automationPath + "/" + row.GetProperty("id").GetString(), new
        {
            action = "trust",
            version = row.GetProperty("version").GetInt32(),
            hash = row.GetProperty("hash").GetString(),
        }, HttpStatusCode.NoContent);
    }

    private static async Task DisableRuleAsync(IssueTrackingTests.Ctx ctx, string automationPath, string kind, string name, bool global = false)
    {
        var state = await ctx.JsonAsync(HttpMethod.Get, automationPath);
        var row = state.GetProperty("rules").EnumerateArray().Single(r =>
            r.GetProperty("rule").GetProperty("kind").GetString() == kind
            && r.GetProperty("rule").GetProperty("name").GetString() == name
            && r.GetProperty("rule").GetProperty("global").GetBoolean() == global);
        await ctx.JsonAsync(HttpMethod.Post, automationPath + "/" + row.GetProperty("id").GetString(), new
        {
            action = "disable",
            version = row.GetProperty("version").GetInt32(),
            hash = row.GetProperty("hash").GetString(),
        }, HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Ticket_chat_lists_recently_trusted_skills_for_each_provider()
    {
        await using var env = await SessionsTests.SetupAsync(tickets: 1);
        var automationPath = $"/api/projects/{env.ProjectId}/automation";
        var slashPath = $"/api/projects/{env.ProjectId}/slash-commands?ticketId={env.Tickets[0]}";
        await env.Ctx.JsonAsync(HttpMethod.Put, automationPath, SkillRule("awaiting_review", "# Awaiting review"), HttpStatusCode.NoContent);
        await SaveAndTrustAsync(env.Ctx, automationPath, SkillRule("next_turn", "# Shared skill\nHidden skill body"));
        await SaveAndTrustAsync(env.Ctx, automationPath, SkillRule("review_only", "# Review skill", step: "codeReview"));
        await SaveAndTrustAsync(env.Ctx, automationPath, SkillRule("codex_only", "# Codex skill", provider: "codex"));

        foreach (var provider in new[] { "claudeCode", "codex", "geminiCli" })
        {
            var commands = await env.Ctx.JsonAsync(HttpMethod.Get, $"{slashPath}&provider={provider}");
            var skills = commands.EnumerateArray().Where(item => item.GetProperty("action").GetString() == "applySkill")
                .Select(item => item.GetProperty("name").GetString()).ToList();
            Assert.Equal(provider == "codex" ? ["skill:codex_only", "skill:next_turn"] : new[] { "skill:next_turn" },
                skills.OrderBy(name => name, StringComparer.Ordinal));
            Assert.DoesNotContain("Hidden skill body", commands.GetRawText(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Preview_skills_catalog_matches_real_step_brief_including_overrides_and_budget_overflow()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        var automationPath = $"/api/projects/{env.ProjectId}/automation";
        var previewPath = $"/api/projects/{env.ProjectId}/agent-config/preview";

        // Global skill overridden by project skill of the same name.
        await SaveAndTrustAsync(env.Ctx, automationPath,
            SkillRule("shared_guide", "# Global Guide\nGLOBAL_SECRET_BODY_DO_NOT_LEAK", step: "*", provider: "*", order: 1, global: true));
        await SaveAndTrustAsync(env.Ctx, automationPath,
            SkillRule("shared_guide", "---\ndescription: Project override description\n---\nPROJECT_SECRET_BODY_DO_NOT_LEAK", step: "explain", provider: "claudeCode", order: 2, global: false));

        // Global-only matching skill.
        await SaveAndTrustAsync(env.Ctx, automationPath,
            SkillRule("global_only", "# Global Checklist\nGLOBAL_ONLY_SECRET_BODY", step: "explain", provider: "*", order: 3, global: true));

        // Excluded skills: other step, other provider, untrusted, disabled, and global masked by disabled project skill.
        await SaveAndTrustAsync(env.Ctx, automationPath,
            SkillRule("impl_only", "# Implement Only\nBody", step: "implement", provider: "*"));
        await SaveAndTrustAsync(env.Ctx, automationPath,
            SkillRule("codex_only", "# Codex Only\nBody", step: "explain", provider: "codex"));
        await env.Ctx.JsonAsync(HttpMethod.Put, automationPath,
            SkillRule("untrusted_skill", "# Untrusted\nBody", step: "explain", provider: "*"), HttpStatusCode.NoContent);
        await SaveAndTrustAsync(env.Ctx, automationPath,
            SkillRule("disabled_skill", "# Disabled\nBody", step: "explain", provider: "*"));
        await DisableRuleAsync(env.Ctx, automationPath, "skill", "disabled_skill");
        await SaveAndTrustAsync(env.Ctx, automationPath,
            SkillRule("masked_global", "# Masked Global\nBody", step: "explain", provider: "*", global: true));
        await SaveAndTrustAsync(env.Ctx, automationPath,
            SkillRule("masked_global", "# Disabled Project Mask\nBody", step: "explain", provider: "*", global: false));
        await DisableRuleAsync(env.Ctx, automationPath, "skill", "masked_global", global: false);

        var preview = await env.Ctx.JsonAsync(HttpMethod.Get, $"{previewPath}?step=explain&provider=claudeCode");
        Assert.Equal(env.ProjectId, preview.GetProperty("projectId").GetString());
        Assert.Equal("explain", preview.GetProperty("step").GetString());
        Assert.Equal("claudeCode", preview.GetProperty("provider").GetString());

        var skills = preview.GetProperty("skills");
        Assert.Equal(StepContracts.SkillCatalogBudget, skills.GetProperty("budgetChars").GetInt32());
        Assert.Equal(1500, skills.GetProperty("budgetChars").GetInt32());
        Assert.Equal(2, skills.GetProperty("totalMatchingCount").GetInt32());
        Assert.Equal(0, skills.GetProperty("omittedCount").GetInt32());

        var entries = skills.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal(2, entries.Count);

        var first = entries[0];
        Assert.Equal("global_only", first.GetProperty("name").GetString());
        Assert.Equal("global", first.GetProperty("scope").GetString());
        Assert.False(first.GetProperty("overridesGlobal").GetBoolean());
        Assert.Equal(1, first.GetProperty("version").GetInt64());
        Assert.Equal("Global Checklist", first.GetProperty("description").GetString());
        Assert.Equal("- global_only (v1): Global Checklist", first.GetProperty("line").GetString());
        Assert.False(string.IsNullOrWhiteSpace(first.GetProperty("id").GetString()));

        var second = entries[1];
        Assert.Equal("shared_guide", second.GetProperty("name").GetString());
        Assert.Equal("project", second.GetProperty("scope").GetString());
        Assert.True(second.GetProperty("overridesGlobal").GetBoolean());
        Assert.Equal("Project override description", second.GetProperty("description").GetString());
        Assert.Equal("- shared_guide (v1): Project override description", second.GetProperty("line").GetString());

        var rawPreview = preview.GetRawText();
        Assert.DoesNotContain("GLOBAL_SECRET_BODY_DO_NOT_LEAK", rawPreview, StringComparison.Ordinal);
        Assert.DoesNotContain("PROJECT_SECRET_BODY_DO_NOT_LEAK", rawPreview, StringComparison.Ordinal);
        Assert.DoesNotContain("GLOBAL_ONLY_SECRET_BODY", rawPreview, StringComparison.Ordinal);

        // Run a real Explain step and verify the preview matches the exact brief section stored in step_runs.
        WorkflowTests.Script(env.Claude,
            new
            {
                match = "Current step: Explain.",
                structured = new
                {
                    summary = "ABC summary",
                    acceptanceCriteria = Array.Empty<string>(),
                    questions = Array.Empty<string>(),
                },
            },
            new
            {
                match = "Current step: Plan.",
                structured = WorkflowTests.Plan,
            },
            new
            {
                match = "Current step: Implement.",
                structured = new
                {
                    summary = "Done",
                    filesChanged = Array.Empty<string>(),
                },
            });
        await WorkflowTests.StartAsync(env);
        await WorkflowTests.MoveToPlanAfterExplainAsync(env);
        await WorkflowTests.WaitAsync(env, "testing/blocked");

        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        await using var conn = await db.OpenReadAsync();
        var row = await conn.QuerySingleAsync<(string Brief, string SectionsJson)>(
            "SELECT brief AS Brief, brief_sections_json AS SectionsJson FROM step_runs WHERE ticket_id = @ticket AND step = 'explain' ORDER BY started_at DESC LIMIT 1",
            new
            {
                ticket = env.Tickets[0],
            });

        using var sectionsDoc = JsonDocument.Parse(row.SectionsJson);
        var skillsSection = sectionsDoc.RootElement.EnumerateArray()
            .Single(s => s.GetProperty("key").GetString() == "skills")
            .GetProperty("text")
            .GetString()!;

        Assert.Equal(skillsSection.Length, skills.GetProperty("usedChars").GetInt32());
        foreach (var entry in entries)
        {
            Assert.Contains(entry.GetProperty("line").GetString()!, skillsSection, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("impl_only", row.Brief, StringComparison.Ordinal);
        Assert.DoesNotContain("codex_only", row.Brief, StringComparison.Ordinal);
        Assert.DoesNotContain("untrusted_skill", row.Brief, StringComparison.Ordinal);
        Assert.DoesNotContain("disabled_skill", row.Brief, StringComparison.Ordinal);
        Assert.DoesNotContain("masked_global", row.Brief, StringComparison.Ordinal);

        // Overflow test: add 25 matching trusted skills for step=plan to exceed the 1,500-char budget.
        for (var i = 1; i <= 25; i++)
        {
            await SaveAndTrustAsync(env.Ctx, automationPath,
                SkillRule(
                    $"my_skill_{i:D2}",
                    $"# Concise skill description number {i:D2} with enough detail to exceed the 1500 character catalog budget cleanly.\nBody {i:D2}",
                    step: "plan",
                    provider: "claudeCode",
                    order: i));
        }

        var overflowPreview = await env.Ctx.JsonAsync(HttpMethod.Get, $"{previewPath}?step=plan&provider=claudeCode");
        var overflowSkills = overflowPreview.GetProperty("skills");
        var automation = env.Ctx.F.App.Services.GetRequiredService<IAutomation>();
        var realCatalog = await automation.SkillCatalogAsync(env.ProjectId, "plan", "claudeCode");
        var realSection = StepContracts.BuildSkillCatalogSection(realCatalog);

        var overflowEntries = overflowSkills.GetProperty("entries").EnumerateArray().ToList();
        var omittedCount = overflowSkills.GetProperty("omittedCount").GetInt32();
        var totalMatching = overflowSkills.GetProperty("totalMatchingCount").GetInt32();
        var usedChars = overflowSkills.GetProperty("usedChars").GetInt32();

        Assert.Equal(1500, overflowSkills.GetProperty("budgetChars").GetInt32());
        Assert.Equal(realCatalog.Count, totalMatching);
        Assert.Equal(25, totalMatching);
        Assert.True(overflowEntries.Count > 0);
        Assert.True(omittedCount > 1);
        Assert.Equal(totalMatching, overflowEntries.Count + omittedCount);
        Assert.Equal(realSection.Length, usedChars);
        Assert.True(usedChars <= 1500);
        Assert.Contains($"{omittedCount} more skills omitted", realSection, StringComparison.Ordinal);

        foreach (var entry in overflowEntries)
        {
            Assert.Contains(entry.GetProperty("line").GetString()!, realSection, StringComparison.Ordinal);
        }

        var includedNames = overflowEntries.Select(e => e.GetProperty("name").GetString()!).ToHashSet(StringComparer.Ordinal);
        foreach (var omitted in realCatalog.Where(s => !includedNames.Contains(s.Name)))
        {
            Assert.DoesNotContain($"- {omitted.Name} (v{omitted.Version})", realSection, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Preview_mcp_tools_match_agent_mcp_proxy_tools_list_one_for_one()
    {
        var ctx = await IssueTrackingTests.SetupAsync();
        await using var _ = ctx;
        using var repoA = await GitTestRepo.CreateAsync();
        using var repoB = await GitTestRepo.CreateAsync();

        var projectA = (await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
        {
            path = repoA.Path,
        }, HttpStatusCode.Created)).GetProperty("id").GetString()!;
        var projectB = (await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
        {
            path = repoB.Path,
        }, HttpStatusCode.Created)).GetProperty("id").GetString()!;

        var previewUrlA = $"/api/projects/{projectA}/agent-config/preview?step=plan&provider=claudeCode";

        // Before connecting Jira, jiraConnected is false while allowlisted Jira tools match tools/list.
        var disconnectedPreview = await ctx.JsonAsync(HttpMethod.Get, previewUrlA);
        Assert.False(disconnectedPreview.GetProperty("mcpTools").GetProperty("jiraConnected").GetBoolean());

        await ctx.ConnectAsync();

        var automationA = $"/api/projects/{projectA}/automation";
        var automationB = $"/api/projects/{projectB}/automation";

        // Trusted enabled project MCP tool in project A.
        await SaveAndTrustAsync(ctx, automationA, McpRule("getOrders"));

        // Untrusted project MCP tool in project A (must be excluded).
        await ctx.JsonAsync(HttpMethod.Put, automationA, McpRule("listAudit"), HttpStatusCode.NoContent);

        // Disabled project MCP tool in project A (must be excluded).
        await SaveAndTrustAsync(ctx, automationA, McpRule("readSecret"));
        await DisableRuleAsync(ctx, automationA, "mcp", "readSecret");

        // Trusted MCP tool in project B (must not leak into project A).
        await SaveAndTrustAsync(ctx, automationB, McpRule("getOtherProject"));

        var preview = await ctx.JsonAsync(HttpMethod.Get, previewUrlA);
        var mcpTools = preview.GetProperty("mcpTools");
        Assert.True(mcpTools.GetProperty("jiraConnected").GetBoolean());

        static List<(string Name, string Description)> ReadGroup(JsonElement parent, string property) =>
            [.. parent.GetProperty(property).EnumerateArray()
                .Select(t => (t.GetProperty("name").GetString()!, t.GetProperty("description").GetString()!))];

        var kanbanshiftTools = ReadGroup(mcpTools, "kanbanshift");
        var jiraTools = ReadGroup(mcpTools, "jira");
        var projectTools = ReadGroup(mcpTools, "project");

        Assert.Contains(kanbanshiftTools, t => t.Name == AgentMcpHandlers.TicketContextTool);
        Assert.Contains(kanbanshiftTools, t => t.Name == AgentMcpHandlers.GetSkillTool);
        Assert.Contains(jiraTools, t => t.Name == "getJiraIssue");
        Assert.Contains(jiraTools, t => t.Name == "executeRead");
        Assert.Single(projectTools);
        Assert.Equal("project_getOrders", projectTools[0].Name);

        var proxy = ctx.F.App.Services.GetRequiredService<IAgentMcpProxy>();
        await using var client = await McpProxyTests.ConnectAgentAsync(proxy.Grant("s-preview-mcp", projectA, null, workflowStep: "plan", provider: "claudeCode"));
        var liveTools = (await client.ListToolsAsync())
            .Select(t => (t.Name, t.Description ?? string.Empty))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        var previewAll = kanbanshiftTools
            .Concat(jiraTools)
            .Concat(projectTools)
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(liveTools, previewAll);
        Assert.DoesNotContain(previewAll, t => t.Name is "project_listAudit" or "project_readSecret" or "project_getOtherProject" or "executeWrite" or "discover");
    }

    [Fact]
    public async Task Preview_hooks_match_step_mark_overrides_and_trust_state_and_never_execute()
    {
        await using var env = await SessionsTests.SetupAsync();
        var automationPath = $"/api/projects/{env.ProjectId}/automation";
        var previewPath = $"/api/projects/{env.ProjectId}/agent-config/preview";

        // Global active hook on all steps.
        await SaveAndTrustAsync(env.Ctx, automationPath,
            HookRule("global_check", "echo global-ok", evt: "BeforeStepStart", step: "*", order: 1, blocking: false, global: true));

        // Global hook overridden by project hook of the same name.
        await SaveAndTrustAsync(env.Ctx, automationPath,
            HookRule("shared_hook", "echo global-shared", evt: "BeforeStepStart", step: "*", order: 2, blocking: false, global: true));
        await SaveAndTrustAsync(env.Ctx, automationPath,
            HookRule("shared_hook", "echo project-shared", evt: "BeforeStepStart", step: "plan", order: 5, blocking: true, global: false));

        // Untrusted project hook for plan.
        await env.Ctx.JsonAsync(HttpMethod.Put, automationPath,
            HookRule("untrusted_plan", "echo untrusted", evt: "BeforeAgentStart", step: "plan", order: 6, blocking: false, global: false),
            HttpStatusCode.NoContent);

        // Disabled project hook for plan.
        await SaveAndTrustAsync(env.Ctx, automationPath,
            HookRule("disabled_plan", "echo disabled", evt: "AfterStepComplete", step: "plan", order: 7, blocking: false, global: false));
        await DisableRuleAsync(env.Ctx, automationPath, "hook", "disabled_plan");

        // Hook restricted to another step (implement).
        await SaveAndTrustAsync(env.Ctx, automationPath,
            HookRule("impl_only_hook", "echo impl", evt: "BeforeStepStart", step: "implement", order: 8, blocking: true, global: false));

        // Hook for BeforeTesting (step="*", should appear only for testing, not plan or implement).
        await SaveAndTrustAsync(env.Ctx, automationPath,
            HookRule("testing_only_hook", "echo test-pre", evt: "BeforeTesting", step: "*", order: 9, blocking: true, global: false));

        // Repository-suggested hook whose script changes on disk after trust: preview stays read-only and marks it inactive.
        var repoHookDir = Directory.CreateDirectory(Path.Combine(env.Repo.Path, ".kanbanshift")).FullName;
        var scriptPath = Path.Combine(repoHookDir, "repo_guard" + RepositoryManifestReader.ScriptExtension);
        await File.WriteAllTextAsync(scriptPath, "echo repo-v1");
        await File.WriteAllTextAsync(Path.Combine(repoHookDir, "hooks.json"),
            """[{"name":"repo_guard","event":"BeforeStepStart","script":true,"blocking":true,"order":12}]""");
        var initialState = await env.Ctx.JsonAsync(HttpMethod.Get, automationPath);
        var suggestion = Assert.Single(initialState.GetProperty("suggestions").EnumerateArray());
        await env.Ctx.JsonAsync(HttpMethod.Put, automationPath, suggestion, HttpStatusCode.NoContent);
        var afterSaveState = await env.Ctx.JsonAsync(HttpMethod.Get, automationPath);
        var repoRow = afterSaveState.GetProperty("rules").EnumerateArray()
            .Single(r => r.GetProperty("rule").GetProperty("name").GetString() == "repo_guard");
        await env.Ctx.JsonAsync(HttpMethod.Post, automationPath + "/" + repoRow.GetProperty("id").GetString(), new
        {
            action = "trust",
            version = repoRow.GetProperty("version").GetInt32(),
            hash = repoRow.GetProperty("hash").GetString(),
        }, HttpStatusCode.NoContent);
        await File.WriteAllTextAsync(scriptPath, "echo repo-tampered");

        var planPreview = await env.Ctx.JsonAsync(HttpMethod.Get, $"{previewPath}?step=plan&provider=claudeCode");
        var planHooks = planPreview.GetProperty("hooks").EnumerateArray().ToList();
        var byName = planHooks.ToDictionary(h => h.GetProperty("name").GetString()!, StringComparer.Ordinal);

        Assert.Contains("global_check", byName.Keys);
        Assert.Equal("global", byName["global_check"].GetProperty("scope").GetString());
        Assert.False(byName["global_check"].GetProperty("overridesGlobal").GetBoolean());
        Assert.True(byName["global_check"].GetProperty("trusted").GetBoolean());
        Assert.True(byName["global_check"].GetProperty("enabled").GetBoolean());
        Assert.True(byName["global_check"].GetProperty("active").GetBoolean());
        Assert.False(byName["global_check"].GetProperty("blocking").GetBoolean());

        Assert.Contains("shared_hook", byName.Keys);
        Assert.Equal("project", byName["shared_hook"].GetProperty("scope").GetString());
        Assert.True(byName["shared_hook"].GetProperty("overridesGlobal").GetBoolean());
        Assert.True(byName["shared_hook"].GetProperty("blocking").GetBoolean());
        Assert.True(byName["shared_hook"].GetProperty("active").GetBoolean());
        Assert.Equal("plan", byName["shared_hook"].GetProperty("step").GetString());

        Assert.Contains("untrusted_plan", byName.Keys);
        Assert.False(byName["untrusted_plan"].GetProperty("trusted").GetBoolean());
        Assert.False(byName["untrusted_plan"].GetProperty("enabled").GetBoolean());
        Assert.False(byName["untrusted_plan"].GetProperty("active").GetBoolean());

        Assert.Contains("disabled_plan", byName.Keys);
        Assert.False(byName["disabled_plan"].GetProperty("trusted").GetBoolean());
        Assert.False(byName["disabled_plan"].GetProperty("enabled").GetBoolean());
        Assert.False(byName["disabled_plan"].GetProperty("active").GetBoolean());

        Assert.Contains("repo_guard", byName.Keys);
        Assert.False(byName["repo_guard"].GetProperty("trusted").GetBoolean());
        Assert.False(byName["repo_guard"].GetProperty("enabled").GetBoolean());
        Assert.False(byName["repo_guard"].GetProperty("active").GetBoolean());

        Assert.DoesNotContain("impl_only_hook", byName.Keys);
        Assert.DoesNotContain("testing_only_hook", byName.Keys);

        // Previewing testing includes BeforeTesting and excludes plan-scoped hooks.
        var testingPreview = await env.Ctx.JsonAsync(HttpMethod.Get, $"{previewPath}?step=testing&provider=claudeCode");
        var testingNames = testingPreview.GetProperty("hooks").EnumerateArray().Select(h => h.GetProperty("name").GetString()!).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("testing_only_hook", testingNames);
        Assert.Contains("global_check", testingNames);
        Assert.DoesNotContain("shared_hook", testingNames);
        Assert.DoesNotContain("impl_only_hook", testingNames);
        Assert.DoesNotContain("untrusted_plan", testingNames);

        // Previewing implement includes impl_only_hook and excludes plan/testing hooks.
        var implPreview = await env.Ctx.JsonAsync(HttpMethod.Get, $"{previewPath}?step=implement&provider=claudeCode");
        var implNames = implPreview.GetProperty("hooks").EnumerateArray().Select(h => h.GetProperty("name").GetString()!).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("impl_only_hook", implNames);
        Assert.Contains("global_check", implNames);
        Assert.DoesNotContain("shared_hook", implNames);
        Assert.DoesNotContain("testing_only_hook", implNames);

        // Preview NEVER executes hooks and NEVER writes to SQLite.
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        await using var conn = await db.OpenReadAsync();
        Assert.Equal(0, await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM hook_runs"));
        Assert.Equal(1, await conn.ExecuteScalarAsync<long>(
            "SELECT enabled FROM automation_rules WHERE owner = @project AND kind = 'hook' AND name = 'repo_guard'",
            new
            {
                project = env.ProjectId,
            }));
    }

    [Fact]
    public async Task Preview_permissions_reflect_approval_defaults_read_only_override_builtin_tiers_and_project_rules_only()
    {
        await using var env = await SessionsTests.SetupAsync();
        var previewPath = $"/api/projects/{env.ProjectId}/agent-config/preview";

        await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{env.ProjectId}/approval-modes/claudeCode", new
        {
            approvalMode = "autoEdits",
        });
        await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{env.ProjectId}/approval-modes/codex", new
        {
            approvalMode = "fullAccess",
            confirmFullAccess = true,
        });

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/permission-rules", new
        {
            kind = "command",
            pattern = "npm run custom-check",
            decision = "allow",
        });
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/permission-rules", new
        {
            kind = "tool",
            pattern = "webfetch",
            decision = "deny",
        });

        // Add a ticket-scoped rule that must NEVER leak into the project preview.
        var permissionStore = env.Ctx.F.App.Services.GetRequiredService<PermissionRules>();
        await permissionStore.AddAsync(env.ProjectId, env.Tickets[0], PermissionRuleKind.Command, "make ticket-only", PermissionRuleDecision.Allow, "approval");

        // Write step (implement) uses the project's approval default for the selected provider.
        var implClaude = await env.Ctx.JsonAsync(HttpMethod.Get, $"{previewPath}?step=implement&provider=claudeCode");
        var implPerms = implClaude.GetProperty("permissions");
        Assert.False(implPerms.GetProperty("readOnlyStep").GetBoolean());
        Assert.Equal("autoEdits", implPerms.GetProperty("projectDefaultApprovalMode").GetString());
        Assert.Equal("autoEdits", implPerms.GetProperty("effectiveApprovalMode").GetString());

        var implCodex = await env.Ctx.JsonAsync(HttpMethod.Get, $"{previewPath}?step=implement&provider=codex");
        var codexPerms = implCodex.GetProperty("permissions");
        Assert.False(codexPerms.GetProperty("readOnlyStep").GetBoolean());
        Assert.Equal("fullAccess", codexPerms.GetProperty("projectDefaultApprovalMode").GetString());
        Assert.Equal("fullAccess", codexPerms.GetProperty("effectiveApprovalMode").GetString());

        // Read-only steps keep projectDefaultApprovalMode visible while effectiveApprovalMode stays readOnly (D15).
        foreach (var readOnlyStep in new[] { "explain", "plan", "codeReview" })
        {
            var ro = await env.Ctx.JsonAsync(HttpMethod.Get, $"{previewPath}?step={readOnlyStep}&provider=codex");
            var perms = ro.GetProperty("permissions");
            Assert.True(perms.GetProperty("readOnlyStep").GetBoolean());
            Assert.Equal("fullAccess", perms.GetProperty("projectDefaultApprovalMode").GetString());
            Assert.Equal("readOnly", perms.GetProperty("effectiveApprovalMode").GetString());
        }

        // Built-in tiers match PermissionPolicy.BuiltInSummary verbatim.
        var builtIn = implPerms.GetProperty("builtIn");
        var denied = builtIn.GetProperty("alwaysDenied").EnumerateArray().Select(x => x.GetString()!).ToList();
        var allowed = builtIn.GetProperty("alwaysAllowed").EnumerateArray().Select(x => x.GetString()!).ToList();
        Assert.Equal(PermissionPolicy.BuiltInSummary.AlwaysDenied, denied);
        Assert.Equal(PermissionPolicy.BuiltInSummary.AlwaysAllowed, allowed);

        // Project rules include only ticketId == null rules and exclude ticket-scoped rules.
        var projectRules = implPerms.GetProperty("projectRules").EnumerateArray().ToList();
        Assert.Equal(2, projectRules.Count);
        Assert.All(projectRules, r => Assert.Equal(JsonValueKind.Null, r.GetProperty("ticketId").ValueKind));
        var patterns = projectRules.Select(r => r.GetProperty("pattern").GetString()!).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("npm run custom-check", patterns);
        Assert.Contains("webfetch", patterns);
        Assert.DoesNotContain("make ticket-only", patterns);
    }

    [Fact]
    public async Task Preview_memory_returns_verified_count_and_would_inject_without_leaking_content()
    {
        await using var env = await SessionsTests.SetupAsync();
        var memoryPath = $"/api/projects/{env.ProjectId}/memory";
        var previewPath = $"/api/projects/{env.ProjectId}/agent-config/preview";

        var emptyPreview = await env.Ctx.JsonAsync(HttpMethod.Get, $"{previewPath}?step=plan&provider=claudeCode");
        var emptyMemory = emptyPreview.GetProperty("memory");
        Assert.Equal(0, emptyMemory.GetProperty("verifiedCount").GetInt32());
        Assert.False(emptyMemory.GetProperty("wouldInject").GetBoolean());

        const string VerifiedAlpha = "UNIQUE_VERIFIED_MEMORY_FACT_ALPHA";
        const string VerifiedBeta = "UNIQUE_VERIFIED_MEMORY_FACT_BETA";
        const string CandidateGamma = "UNIQUE_CANDIDATE_MEMORY_FACT_GAMMA";
        const string ArchivedDelta = "UNIQUE_ARCHIVED_MEMORY_FACT_DELTA";

        foreach (var body in new[] { VerifiedAlpha, VerifiedBeta, CandidateGamma, ArchivedDelta })
        {
            await env.Ctx.JsonAsync(HttpMethod.Post, memoryPath, new
            {
                action = "add",
                body,
            }, HttpStatusCode.NoContent);
        }

        var list = (await env.Ctx.JsonAsync(HttpMethod.Get, memoryPath)).GetProperty("items");
        var byBody = list.EnumerateArray().ToDictionary(m => m.GetProperty("body").GetString()!, StringComparer.Ordinal);

        foreach (var body in new[] { VerifiedAlpha, VerifiedBeta, ArchivedDelta })
        {
            var item = byBody[body];
            await env.Ctx.JsonAsync(HttpMethod.Post, memoryPath, new
            {
                action = "verify",
                id = item.GetProperty("id").GetString(),
                revision = item.GetProperty("revision").GetInt32(),
                body = "",
            }, HttpStatusCode.NoContent);
        }

        var afterVerify = (await env.Ctx.JsonAsync(HttpMethod.Get, memoryPath))
            .GetProperty("items")
            .EnumerateArray()
            .Single(m => m.GetProperty("body").GetString() == ArchivedDelta);
        await env.Ctx.JsonAsync(HttpMethod.Post, memoryPath, new
        {
            action = "archive",
            id = afterVerify.GetProperty("id").GetString(),
            revision = afterVerify.GetProperty("revision").GetInt32(),
            body = "",
        }, HttpStatusCode.NoContent);

        // All 4 memories added via action="add" are immediately active (verified); archiving ArchivedDelta leaves verifiedCount == 3 with zero memory content anywhere in the response.
        var planPreview = await env.Ctx.JsonAsync(HttpMethod.Get, $"{previewPath}?step=plan&provider=claudeCode");
        var planMemory = planPreview.GetProperty("memory");
        Assert.Equal(3, planMemory.GetProperty("verifiedCount").GetInt32());
        Assert.True(planMemory.GetProperty("wouldInject").GetBoolean());
        Assert.Equal(["verifiedCount", "wouldInject"],
            planMemory.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));

        var raw = planPreview.GetRawText();
        Assert.DoesNotContain(VerifiedAlpha, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(VerifiedBeta, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(CandidateGamma, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(ArchivedDelta, raw, StringComparison.Ordinal);

        // Non-agent steps never inject memory even when verified memories exist.
        foreach (var nonAgentStep in new[] { "backlog", "testing", "done" })
        {
            var nonAgentPreview = await env.Ctx.JsonAsync(HttpMethod.Get, $"{previewPath}?step={nonAgentStep}&provider=claudeCode");
            var nonAgentMemory = nonAgentPreview.GetProperty("memory");
            Assert.Equal(3, nonAgentMemory.GetProperty("verifiedCount").GetInt32());
            Assert.False(nonAgentMemory.GetProperty("wouldInject").GetBoolean());
        }
    }

    [Fact]
    public async Task Preview_validates_project_step_and_provider_and_accepts_gemini_aliases()
    {
        await using var env = await SessionsTests.SetupAsync();
        var previewPath = $"/api/projects/{env.ProjectId}/agent-config/preview";

        // Unknown project returns 404.
        await env.Ctx.JsonAsync(HttpMethod.Get, "/api/projects/unknown-project/agent-config/preview?step=plan&provider=claudeCode",
            expected: HttpStatusCode.NotFound);

        // Missing or invalid step / provider returns 400.
        foreach (var query in new[]
                 {
                     "",
                     "?step=plan",
                     "?provider=claudeCode",
                     "?step=notAStep&provider=claudeCode",
                     "?step=0&provider=claudeCode",
                     "?step=*&provider=claudeCode",
                     "?step=plan&provider=unknownProvider",
                     "?step=plan&provider=0",
                 })
        {
            await env.Ctx.JsonAsync(HttpMethod.Get, previewPath + query, expected: HttpStatusCode.BadRequest);
        }

        // Both gemini and geminiCli (case-insensitive) normalize to geminiCli.
        foreach (var providerAlias in new[] { "gemini", "GEMINI", "geminiCli", "GeminiCli" })
        {
            var res = await env.Ctx.JsonAsync(HttpMethod.Get, $"{previewPath}?step=CODEREVIEW&provider={providerAlias}");
            Assert.Equal("codeReview", res.GetProperty("step").GetString());
            Assert.Equal("geminiCli", res.GetProperty("provider").GetString());
        }

        // All canonical workflow steps return 200 with normalized camelCase names. Plan Review was a step once, and saved settings still name it.
        foreach (var (input, expected) in new[]
                 {
                     ("backlog", "backlog"),
                     ("EXPLAIN", "explain"),
                     ("plan", "plan"),
                     ("PlanReview", "plan"),
                     ("implement", "implement"),
                     ("testing", "testing"),
                     ("CodeReview", "codeReview"),
                     ("done", "done"),
                 })
        {
            var res = await env.Ctx.JsonAsync(HttpMethod.Get, $"{previewPath}?step={input}&provider=claudeCode");
            Assert.Equal(expected, res.GetProperty("step").GetString());
        }
    }

    [Fact]
    public void Workflow_step_catalog_matches_all_columns_and_step_contracts_modes()
    {
        foreach (var column in Enum.GetValues<Column>())
        {
            var meta = WorkflowStepCatalog.Get(column);
            Assert.Equal(column, meta.Column);
            Assert.Equal(WorkflowEngine.ColumnDb(column), meta.Name);
            Assert.True(WorkflowStepCatalog.TryParse(meta.Name, out var parsed));
            Assert.Equal(meta, parsed);

            if (meta.IsAgentStep)
            {
                var spec = StepContracts.Spec(column);
                Assert.Equal(spec.Mode != AgentMode.Write, meta.ReadOnlyStep);
                Assert.True(meta.InjectsMemory);
            }
            else
            {
                Assert.True(meta.ReadOnlyStep);
                Assert.False(meta.InjectsMemory);
                Assert.Throws<ArgumentOutOfRangeException>(() => StepContracts.Spec(column));
            }
        }
    }
}
