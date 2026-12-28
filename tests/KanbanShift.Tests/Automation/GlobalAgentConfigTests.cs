using System.Net;
using System.Text.Json;
using KanbanShift.Modules.Automation;
using KanbanShift.Modules.Automation.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

public sealed class GlobalAgentConfigTests
{
    private static Rule SkillRule(string name, string body, string step = "*", string provider = "*", int order = 10, bool global = false) =>
        new("skill", name, body, "BeforeStepStart", step, provider, order, 60, false, global, false);

    private static Rule HookRule(string name, string body, string evt = "BeforeStepStart", string step = "*", int order = 10, bool blocking = false, bool global = false) =>
        new("hook", name, body, evt, step, "*", order, 5, blocking, global, false);

    [Fact]
    public void A_shared_hook_only_matches_the_selected_steps()
    {
        var hook = HookRule("check", "git status", step: "implement,plan", global: true);
        Assert.True(AutomationStore.HookMatchesStep(hook, "plan"));
        Assert.True(AutomationStore.HookMatchesStep(hook, "implement"));
        Assert.False(AutomationStore.HookMatchesStep(hook, "testing"));
        Assert.False(AutomationStore.HookMatchesStep(hook, "codeReview"));
    }

    private static Rule McpRule(string name, string endpoint = "https://example.invalid/mcp") =>
        new("mcp", name, endpoint, "BeforeStepStart", "*", "*", 10, 60, false, false, false);

    private static async Task<string> CreateProjectAsync(IssueTrackingTests.Ctx ctx, string repoPath, string name)
    {
        var created = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
        {
            path = repoPath,
            name,
        }, HttpStatusCode.Created);
        return created.GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> SaveProjectRuleAsync(IssueTrackingTests.Ctx ctx, string projectId, Rule rule, bool trust = false)
    {
        var path = $"/api/projects/{projectId}/automation";
        await ctx.JsonAsync(HttpMethod.Put, path, rule, HttpStatusCode.NoContent);
        var state = await ctx.JsonAsync(HttpMethod.Get, path);
        var row = state.GetProperty("rules").EnumerateArray().Single(r =>
            r.GetProperty("rule").GetProperty("kind").GetString() == rule.Kind
            && string.Equals(r.GetProperty("rule").GetProperty("name").GetString(), rule.Name, StringComparison.OrdinalIgnoreCase)
            && r.GetProperty("rule").GetProperty("global").GetBoolean() == rule.Global);

        if (trust)
        {
            await ctx.JsonAsync(HttpMethod.Post, path + "/" + row.GetProperty("id").GetString(), new
            {
                action = "trust",
                version = row.GetProperty("version").GetInt64(),
                hash = row.GetProperty("hash").GetString(),
            }, HttpStatusCode.NoContent);
            state = await ctx.JsonAsync(HttpMethod.Get, path);
            row = state.GetProperty("rules").EnumerateArray().Single(r =>
                r.GetProperty("id").GetString() == row.GetProperty("id").GetString());
        }

        return row;
    }

    private static async Task<JsonElement> SaveGlobalRuleAsync(IssueTrackingTests.Ctx ctx, object payload, bool trust = false)
    {
        var saved = await ctx.JsonAsync(HttpMethod.Put, "/api/agent-config/global", payload, HttpStatusCode.OK);
        if (!trust)
        {
            return saved;
        }

        var id = saved.GetProperty("id").GetString()!;
        var summary = await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/global/{id}", new
        {
            action = "trust",
            version = saved.GetProperty("version").GetInt64(),
            hash = saved.GetProperty("hash").GetString(),
        }, HttpStatusCode.OK);

        var kind = saved.GetProperty("rule").GetProperty("kind").GetString()!;
        var bucket = kind == "skill" ? "skills" : "hooks";
        return summary.GetProperty(bucket).EnumerateArray().Single(r => r.GetProperty("id").GetString() == id);
    }

    private static HashSet<string> ProjectRefIds(JsonElement ruleDto, string property) =>
        [.. ruleDto.GetProperty(property).EnumerateArray().Select(p => p.GetProperty("projectId").GetString()!)];

    [Fact]
    public async Task Global_endpoint_reports_used_by_overridden_by_and_excludes_project_only_rules()
    {
        await using var ctx = await IssueTrackingTests.SetupAsync();
        using var repoA = await GitTestRepo.CreateAsync();
        using var repoB = await GitTestRepo.CreateAsync();
        using var repoC = await GitTestRepo.CreateAsync();

        var projectA = await CreateProjectAsync(ctx, repoA.Path, "Alpha");
        var projectB = await CreateProjectAsync(ctx, repoB.Path, "Beta");
        var projectC = await CreateProjectAsync(ctx, repoC.Path, "Gamma");

        // Trusted global skill overridden by project Gamma (using different casing).
        var globalSkill = await SaveGlobalRuleAsync(ctx, SkillRule("my_skill", "# Global Style\nKeep code clean.", global: true), trust: true);
        await SaveProjectRuleAsync(ctx, projectC, SkillRule("MY_SKILL", "# Gamma Style\nGamma override.", global: false), trust: true);

        // Untrusted global hook overridden by a disabled project hook in Beta.
        var globalHook = await SaveGlobalRuleAsync(ctx, HookRule("my_hook", "echo global-hook", global: true), trust: false);
        await SaveProjectRuleAsync(ctx, projectB, HookRule("my_hook", "echo beta-override", global: false), trust: false);

        // Project-only rules (must never appear in global skills/hooks lists).
        await SaveProjectRuleAsync(ctx, projectA, SkillRule("local_only_skill", "# Local Only\nAlpha only."), trust: true);
        await SaveProjectRuleAsync(ctx, projectA, HookRule("local_only_hook", "echo local-only"), trust: true);
        await SaveProjectRuleAsync(ctx, projectA, McpRule("getStatus"), trust: true);

        var overview = await ctx.JsonAsync(HttpMethod.Get, "/api/agent-config/global");

        var projectMap = overview.GetProperty("projects").EnumerateArray()
            .ToDictionary(p => p.GetProperty("id").GetString()!, p => p.GetProperty("name").GetString()!, StringComparer.Ordinal);
        Assert.Equal(3, projectMap.Count);
        Assert.Equal("Alpha", projectMap[projectA]);
        Assert.Equal("Beta", projectMap[projectB]);
        Assert.Equal("Gamma", projectMap[projectC]);

        var events = overview.GetProperty("events").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Equal(16, events.Count);
        Assert.Contains("BeforeWorkerWorktree", events);
        Assert.Contains("BeforeWorkerSession", events);
        Assert.Contains("BeforeStepStart", events);
        Assert.Contains("BeforeTesting", events);

        var skillDto = Assert.Single(overview.GetProperty("skills").EnumerateArray());
        Assert.Equal(globalSkill.GetProperty("id").GetString(), skillDto.GetProperty("id").GetString());
        Assert.True(skillDto.GetProperty("enabled").GetBoolean());
        Assert.True(skillDto.GetProperty("trusted").GetBoolean());
        Assert.True(skillDto.GetProperty("rule").GetProperty("global").GetBoolean());
        Assert.Equal(new HashSet<string> { projectA, projectB }, ProjectRefIds(skillDto, "usedBy"));
        var skillOverrides = skillDto.GetProperty("overriddenBy").EnumerateArray().ToList();
        var gammaOverride = Assert.Single(skillOverrides);
        Assert.Equal(projectC, gammaOverride.GetProperty("projectId").GetString());
        Assert.Equal("Gamma", gammaOverride.GetProperty("projectName").GetString());

        var hookDto = Assert.Single(overview.GetProperty("hooks").EnumerateArray());
        Assert.Equal(globalHook.GetProperty("id").GetString(), hookDto.GetProperty("id").GetString());
        Assert.False(hookDto.GetProperty("enabled").GetBoolean());
        Assert.False(hookDto.GetProperty("trusted").GetBoolean());
        Assert.Empty(hookDto.GetProperty("usedBy").EnumerateArray());
        var hookOverride = Assert.Single(hookDto.GetProperty("overriddenBy").EnumerateArray());
        Assert.Equal(projectB, hookOverride.GetProperty("projectId").GetString());
        Assert.Equal("Beta", hookOverride.GetProperty("projectName").GetString());

        // Trust the global hook -> usedBy now contains Alpha and Gamma while Beta stays in overriddenBy.
        var hookId = hookDto.GetProperty("id").GetString()!;
        var afterTrust = await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/global/{hookId}", new
        {
            action = "trust",
            version = hookDto.GetProperty("version").GetInt64(),
            hash = hookDto.GetProperty("hash").GetString(),
        });
        var trustedHookDto = Assert.Single(afterTrust.GetProperty("hooks").EnumerateArray());
        Assert.Equal(new HashSet<string> { projectA, projectC }, ProjectRefIds(trustedHookDto, "usedBy"));
        Assert.Equal(new HashSet<string> { projectB }, ProjectRefIds(trustedHookDto, "overriddenBy"));

        // Disable the global hook -> usedBy clears to [] while overriddenBy still lists Beta.
        var afterDisable = await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/global/{hookId}", new
        {
            action = "disable",
            version = trustedHookDto.GetProperty("version").GetInt64(),
            hash = trustedHookDto.GetProperty("hash").GetString(),
        });
        var disabledHookDto = Assert.Single(afterDisable.GetProperty("hooks").EnumerateArray());
        Assert.False(disabledHookDto.GetProperty("enabled").GetBoolean());
        Assert.False(disabledHookDto.GetProperty("trusted").GetBoolean());
        Assert.Empty(disabledHookDto.GetProperty("usedBy").EnumerateArray());
        Assert.Equal(new HashSet<string> { projectB }, ProjectRefIds(disabledHookDto, "overriddenBy"));

        // Removing project Gamma drops it from projects, usedBy, and overriddenBy.
        await ctx.JsonAsync(HttpMethod.Delete, $"/api/projects/{projectC}", expected: HttpStatusCode.NoContent);
        var afterRemove = await ctx.JsonAsync(HttpMethod.Get, "/api/agent-config/global");
        Assert.Equal(2, afterRemove.GetProperty("projects").GetArrayLength());
        var updatedSkillDto = Assert.Single(afterRemove.GetProperty("skills").EnumerateArray());
        Assert.Empty(updatedSkillDto.GetProperty("overriddenBy").EnumerateArray());
        Assert.Equal(new HashSet<string> { projectA, projectB }, ProjectRefIds(updatedSkillDto, "usedBy"));
    }

    [Fact]
    public async Task Global_crud_and_trust_work_without_projects_and_reject_invalid_inputs()
    {
        await using var ctx = await IssueTrackingTests.SetupAsync();

        // Works with zero projects configured.
        var empty = await ctx.JsonAsync(HttpMethod.Get, "/api/agent-config/global");
        Assert.Empty(empty.GetProperty("projects").EnumerateArray());
        Assert.Empty(empty.GetProperty("skills").EnumerateArray());
        Assert.Empty(empty.GetProperty("hooks").EnumerateArray());

        // Reject MCP tools on global endpoint.
        await ctx.JsonAsync(HttpMethod.Put, "/api/agent-config/global", McpRule("getOrders"), HttpStatusCode.BadRequest);
        await ctx.JsonAsync(HttpMethod.Put, "/api/agent-config/global", new
        {
            kind = "unknown",
            name = "bad_kind",
            body = "hello",
        }, HttpStatusCode.BadRequest);

        // Reject unsafe hook commands, After* blocking hooks, and hooks missing an event.
        await ctx.JsonAsync(HttpMethod.Put, "/api/agent-config/global", HookRule("unsafe_hook", "git push origin main", global: true), HttpStatusCode.BadRequest);
        await ctx.JsonAsync(HttpMethod.Put, "/api/agent-config/global", HookRule("after_block", "echo hi", evt: "AfterStepComplete", blocking: true, global: true), HttpStatusCode.BadRequest);
        await ctx.JsonAsync(HttpMethod.Put, "/api/agent-config/global", new
        {
            kind = "hook",
            name = "missing_event",
            body = "echo ok",
        }, HttpStatusCode.BadRequest);

        // Create global skill even when payload passes global=false and sourceHash -> forced global=true, sourceHash=null, untrusted.
        var createdSkill = await ctx.JsonAsync(HttpMethod.Put, "/api/agent-config/global", new
        {
            kind = "skill",
            name = "my_skill",
            body = "# ABC Checklist\nVerify edge cases.",
            step = "plan",
            provider = "claudeCode",
            global = false,
            sourceHash = "stale-hash",
        }, HttpStatusCode.OK);
        var skillId = createdSkill.GetProperty("id").GetString()!;
        Assert.Equal(1, createdSkill.GetProperty("version").GetInt64());
        Assert.False(createdSkill.GetProperty("enabled").GetBoolean());
        Assert.False(createdSkill.GetProperty("trusted").GetBoolean());
        Assert.True(createdSkill.GetProperty("rule").GetProperty("global").GetBoolean());
        Assert.Equal(JsonValueKind.Null, createdSkill.GetProperty("rule").GetProperty("sourceHash").ValueKind);

        // Create global hook.
        var createdHook = await ctx.JsonAsync(HttpMethod.Put, "/api/agent-config/global", HookRule("my_hook", "echo ok", global: false), HttpStatusCode.OK);
        var hookId = createdHook.GetProperty("id").GetString()!;
        Assert.True(createdHook.GetProperty("rule").GetProperty("global").GetBoolean());
        Assert.False(createdHook.GetProperty("enabled").GetBoolean());
        Assert.False(createdHook.GetProperty("trusted").GetBoolean());

        // Action validation: bad action -> 400, unknown id -> 404, bad hash / version -> 409.
        await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/global/{skillId}", new
        {
            action = "approve",
            version = 1,
            hash = createdSkill.GetProperty("hash").GetString(),
        }, HttpStatusCode.BadRequest);
        await ctx.JsonAsync(HttpMethod.Post, "/api/agent-config/global/missing-id", new
        {
            action = "trust",
            version = 1,
            hash = "abc",
        }, HttpStatusCode.NotFound);
        await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/global/{skillId}", new
        {
            action = "trust",
            version = 1,
            hash = "wrong-hash",
        }, HttpStatusCode.Conflict);
        await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/global/{skillId}", new
        {
            action = "trust",
            version = 99,
            hash = createdSkill.GetProperty("hash").GetString(),
        }, HttpStatusCode.Conflict);

        // Trust global skill.
        var afterTrust = await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/global/{skillId}", new
        {
            action = "trust",
            version = 1,
            hash = createdSkill.GetProperty("hash").GetString(),
        }, HttpStatusCode.OK);
        var trustedSkill = Assert.Single(afterTrust.GetProperty("skills").EnumerateArray());
        Assert.True(trustedSkill.GetProperty("enabled").GetBoolean());
        Assert.True(trustedSkill.GetProperty("trusted").GetBoolean());

        // Editing the trusted global skill increments version and revokes trust.
        var editedSkill = await ctx.JsonAsync(HttpMethod.Put, "/api/agent-config/global", new
        {
            kind = "skill",
            name = "my_skill",
            body = "# ABC Checklist v2\nUpdated steps.",
            step = "plan",
            provider = "claudeCode",
        }, HttpStatusCode.OK);
        Assert.Equal(skillId, editedSkill.GetProperty("id").GetString());
        Assert.Equal(2, editedSkill.GetProperty("version").GetInt64());
        Assert.False(editedSkill.GetProperty("enabled").GetBoolean());
        Assert.False(editedSkill.GetProperty("trusted").GetBoolean());

        // Re-trust version 2, then disable, then delete.
        var afterRetrust = await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/global/{skillId}", new
        {
            action = "trust",
            version = 2,
            hash = editedSkill.GetProperty("hash").GetString(),
        }, HttpStatusCode.OK);
        Assert.True(Assert.Single(afterRetrust.GetProperty("skills").EnumerateArray()).GetProperty("trusted").GetBoolean());

        var afterDisable = await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/global/{skillId}", new
        {
            action = "disable",
            version = 2,
            hash = editedSkill.GetProperty("hash").GetString(),
        }, HttpStatusCode.OK);
        var disabledSkill = Assert.Single(afterDisable.GetProperty("skills").EnumerateArray());
        Assert.False(disabledSkill.GetProperty("enabled").GetBoolean());
        Assert.False(disabledSkill.GetProperty("trusted").GetBoolean());

        var afterDeleteSkill = await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/global/{skillId}", new
        {
            action = "delete",
            version = 2,
            hash = editedSkill.GetProperty("hash").GetString(),
        }, HttpStatusCode.OK);
        Assert.Empty(afterDeleteSkill.GetProperty("skills").EnumerateArray());
        Assert.Single(afterDeleteSkill.GetProperty("hooks").EnumerateArray());

        // Delete hook as well and verify empty list.
        var afterDeleteHook = await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/global/{hookId}", new
        {
            action = "delete",
            version = 1,
        }, HttpStatusCode.OK);
        Assert.Empty(afterDeleteHook.GetProperty("hooks").EnumerateArray());

        // Global action endpoint refuses project-scoped rule IDs with 404.
        using var repo = await GitTestRepo.CreateAsync();
        var projectId = await CreateProjectAsync(ctx, repo.Path, "Alpha");
        var projectSkill = await SaveProjectRuleAsync(ctx, projectId, SkillRule("proj_only", "# Project Only\nBody."), trust: false);
        await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/global/{projectSkill.GetProperty("id").GetString()}", new
        {
            action = "trust",
            version = projectSkill.GetProperty("version").GetInt64(),
            hash = projectSkill.GetProperty("hash").GetString(),
        }, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Copy_endpoint_never_carries_trust_revokes_existing_target_trust_and_validates_inputs()
    {
        await using var ctx = await IssueTrackingTests.SetupAsync();
        using var repoA = await GitTestRepo.CreateAsync();
        using var repoB = await GitTestRepo.CreateAsync();
        using var repoC = await GitTestRepo.CreateAsync();

        var projectA = await CreateProjectAsync(ctx, repoA.Path, "Alpha");
        var projectB = await CreateProjectAsync(ctx, repoB.Path, "Beta");
        var projectC = await CreateProjectAsync(ctx, repoC.Path, "Gamma");
        var automation = ctx.F.App.Services.GetRequiredService<IAutomation>();

        // Trusted, enabled global skill and hook.
        var globalSkill = await SaveGlobalRuleAsync(ctx,
            SkillRule("my_skill", "# Global Skill\nAlways run unit tests.", step: "plan", provider: "claudeCode", global: true),
            trust: true);
        var globalHook = await SaveGlobalRuleAsync(ctx,
            HookRule("my_hook", "echo copied-hook", evt: "BeforeStepStart", step: "*", global: true),
            trust: true);

        // Existing trusted project rules with the same names in Beta.
        var betaOldSkill = await SaveProjectRuleAsync(ctx, projectB,
            SkillRule("my_skill", "# Old Beta Skill\nOld trusted instructions.", step: "plan", provider: "claudeCode"),
            trust: true);
        var betaOldHook = await SaveProjectRuleAsync(ctx, projectB,
            HookRule("my_hook", "echo old-beta", evt: "BeforeStepStart", step: "*"),
            trust: true);

        // Sanity check: before copy, Beta has its trusted skill active.
        var beforeBetaSkill = await automation.GetSkillAsync(projectB, "my_skill", "plan", "claudeCode");
        Assert.NotNull(beforeBetaSkill);
        Assert.Contains("Old trusted instructions", beforeBetaSkill.Body, StringComparison.Ordinal);

        // Copy global skill to Alpha and Beta (with duplicate Alpha in request to verify deduplication).
        var copySkillRes = await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/{globalSkill.GetProperty("id").GetString()}/copy", new
        {
            targetProjectIds = new[] { projectA, projectB, projectA },
        }, HttpStatusCode.OK);

        var copiedSkills = copySkillRes.GetProperty("copied").EnumerateArray().ToList();
        Assert.Equal(2, copiedSkills.Count);

        var alphaCopy = copiedSkills.Single(c => c.GetProperty("projectId").GetString() == projectA);
        Assert.Equal("my_skill", alphaCopy.GetProperty("name").GetString());
        Assert.Equal(1, alphaCopy.GetProperty("version").GetInt64());
        Assert.False(alphaCopy.GetProperty("enabled").GetBoolean());
        Assert.False(alphaCopy.GetProperty("trusted").GetBoolean());

        var betaCopy = copiedSkills.Single(c => c.GetProperty("projectId").GetString() == projectB);
        Assert.Equal(betaOldSkill.GetProperty("id").GetString(), betaCopy.GetProperty("ruleId").GetString());
        Assert.Equal(2, betaCopy.GetProperty("version").GetInt64());
        Assert.False(betaCopy.GetProperty("enabled").GetBoolean());
        Assert.False(betaCopy.GetProperty("trusted").GetBoolean());

        // Neither Alpha nor Beta can inject the copied skill until explicitly trusted; Gamma still uses the global skill.
        Assert.Empty(await automation.SkillCatalogAsync(projectA, "plan", "claudeCode"));
        Assert.Null(await automation.GetSkillAsync(projectA, "my_skill", "plan", "claudeCode"));
        Assert.Empty(await automation.SkillCatalogAsync(projectB, "plan", "claudeCode"));
        Assert.Null(await automation.GetSkillAsync(projectB, "my_skill", "plan", "claudeCode"));
        Assert.Single(await automation.SkillCatalogAsync(projectC, "plan", "claudeCode"));

        // Trusting the copy in Alpha activates it in Alpha only.
        await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectA}/automation/{alphaCopy.GetProperty("ruleId").GetString()}", new
        {
            action = "trust",
            version = alphaCopy.GetProperty("version").GetInt64(),
            hash = alphaCopy.GetProperty("hash").GetString(),
        }, HttpStatusCode.NoContent);
        Assert.Single(await automation.SkillCatalogAsync(projectA, "plan", "claudeCode"));
        Assert.Empty(await automation.SkillCatalogAsync(projectB, "plan", "claudeCode"));

        // Copy global hook to Alpha and Beta -> existing trusted hook in Beta has trust revoked and never runs until re-trusted.
        var copyHookRes = await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/{globalHook.GetProperty("id").GetString()}/copy", new
        {
            targetProjectIds = new[] { projectA, projectB },
        }, HttpStatusCode.OK);
        var copiedHooks = copyHookRes.GetProperty("copied").EnumerateArray().ToList();
        Assert.Equal(2, copiedHooks.Count);
        Assert.All(copiedHooks, h =>
        {
            Assert.False(h.GetProperty("enabled").GetBoolean());
            Assert.False(h.GetProperty("trusted").GetBoolean());
        });
        var betaCopiedHook = copiedHooks.Single(c => c.GetProperty("projectId").GetString() == projectB);
        Assert.Equal(betaOldHook.GetProperty("id").GetString(), betaCopiedHook.GetProperty("ruleId").GetString());
        Assert.Equal(2, betaCopiedHook.GetProperty("version").GetInt64());

        Assert.Null(await automation.FireAsync("BeforeStepStart", new AutomationContext(projectA, "ABC-1", repoA.Path, "plan")));
        Assert.Null(await automation.FireAsync("BeforeStepStart", new AutomationContext(projectB, "ABC-2", repoB.Path, "plan")));
        Assert.Empty((await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectA}/automation")).GetProperty("runs").EnumerateArray());
        Assert.Empty((await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectB}/automation")).GetProperty("runs").EnumerateArray());

        // Trust Beta's copied hook -> now it executes.
        await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectB}/automation/{betaCopiedHook.GetProperty("ruleId").GetString()}", new
        {
            action = "trust",
            version = betaCopiedHook.GetProperty("version").GetInt64(),
            hash = betaCopiedHook.GetProperty("hash").GetString(),
        }, HttpStatusCode.NoContent);
        Assert.Null(await automation.FireAsync("BeforeStepStart", new AutomationContext(projectB, "ABC-2", repoB.Path, "plan")));
        var betaRun = Assert.Single((await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectB}/automation")).GetProperty("runs").EnumerateArray());
        Assert.Equal("passed", betaRun.GetProperty("status").GetString());
        Assert.Contains("copied-hook", betaRun.GetProperty("output").GetString(), StringComparison.Ordinal);

        // Copying a project-scoped trusted rule to another project also starts disabled & untrusted with sourceHash cleared.
        var alphaProjectSkill = await SaveProjectRuleAsync(ctx, projectA,
            SkillRule("project_guide", "# Alpha Guide\nUse clear names.", step: "implement", provider: "*"),
            trust: true);
        var copyProjectSkillRes = await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/{alphaProjectSkill.GetProperty("id").GetString()}/copy", new
        {
            targetProjectIds = new[] { projectC },
        }, HttpStatusCode.OK);
        var gammaCopy = Assert.Single(copyProjectSkillRes.GetProperty("copied").EnumerateArray());
        Assert.Equal(projectC, gammaCopy.GetProperty("projectId").GetString());
        Assert.False(gammaCopy.GetProperty("enabled").GetBoolean());
        Assert.False(gammaCopy.GetProperty("trusted").GetBoolean());
        Assert.Null(await automation.GetSkillAsync(projectC, "project_guide", "implement", "claudeCode"));

        // Validation & error cases.
        await ctx.JsonAsync(HttpMethod.Post, "/api/agent-config/unknown-rule/copy", new
        {
            targetProjectIds = new[] { projectA },
        }, HttpStatusCode.NotFound);
        await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/{globalSkill.GetProperty("id").GetString()}/copy", new
        {
            targetProjectIds = Array.Empty<string>(),
        }, HttpStatusCode.BadRequest);
        await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/{globalSkill.GetProperty("id").GetString()}/copy", new
        {
            targetProjectIds = new[] { "   " },
        }, HttpStatusCode.BadRequest);

        // Unknown target project fails atomically with 404 and writes zero partial copies to Gamma.
        var alphaOnlyHook = await SaveProjectRuleAsync(ctx, projectA, HookRule("atomic_hook", "echo atomic"), trust: true);
        await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/{alphaOnlyHook.GetProperty("id").GetString()}/copy", new
        {
            targetProjectIds = new[] { projectC, "unknown-project" },
        }, HttpStatusCode.NotFound);
        var gammaRules = (await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectC}/automation")).GetProperty("rules").EnumerateArray();
        Assert.DoesNotContain(gammaRules, r => r.GetProperty("rule").GetProperty("name").GetString() == "atomic_hook");

        // MCP rules cannot be copied.
        var mcpRule = await SaveProjectRuleAsync(ctx, projectA, McpRule("getOrders"), trust: true);
        await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/{mcpRule.GetProperty("id").GetString()}/copy", new
        {
            targetProjectIds = new[] { projectB },
        }, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Promote_endpoint_creates_untrusted_global_revokes_existing_global_trust_and_validates_inputs()
    {
        await using var ctx = await IssueTrackingTests.SetupAsync();
        using var repoA = await GitTestRepo.CreateAsync();
        using var repoB = await GitTestRepo.CreateAsync();

        var projectA = await CreateProjectAsync(ctx, repoA.Path, "Alpha");
        var projectB = await CreateProjectAsync(ctx, repoB.Path, "Beta");
        var automation = ctx.F.App.Services.GetRequiredService<IAutomation>();

        // Create and trust project skill & hook in Alpha.
        var alphaSkill = await SaveProjectRuleAsync(ctx, projectA,
            SkillRule("promo_skill", "# Promo Skill\nVersion one rules.", step: "plan", provider: "claudeCode"),
            trust: true);
        var alphaHook = await SaveProjectRuleAsync(ctx, projectA,
            HookRule("promo_hook", "echo promoted-hook", evt: "BeforeStepStart", step: "*"),
            trust: true);

        var alphaSkillId = alphaSkill.GetProperty("id").GetString()!;
        var alphaHookId = alphaHook.GetProperty("id").GetString()!;

        // Promote trusted project skill -> new global rule is disabled and untrusted, original project rule stays untouched.
        var promotedSkill = await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/{alphaSkillId}/promote", expected: HttpStatusCode.OK);
        var globalSkillId = promotedSkill.GetProperty("id").GetString()!;
        Assert.NotEqual(alphaSkillId, globalSkillId);
        Assert.Equal(1, promotedSkill.GetProperty("version").GetInt64());
        Assert.False(promotedSkill.GetProperty("enabled").GetBoolean());
        Assert.False(promotedSkill.GetProperty("trusted").GetBoolean());
        Assert.True(promotedSkill.GetProperty("rule").GetProperty("global").GetBoolean());
        Assert.Equal(JsonValueKind.Null, promotedSkill.GetProperty("rule").GetProperty("sourceHash").ValueKind);
        Assert.Empty(promotedSkill.GetProperty("usedBy").EnumerateArray());
        Assert.Equal(new HashSet<string> { projectA }, ProjectRefIds(promotedSkill, "overriddenBy"));

        // Alpha still works via its untouched project rule; Beta does not receive the untrusted global skill.
        Assert.NotNull(await automation.GetSkillAsync(projectA, "promo_skill", "plan", "claudeCode"));
        Assert.Null(await automation.GetSkillAsync(projectB, "promo_skill", "plan", "claudeCode"));

        // Trust the promoted global skill -> Beta now receives it.
        await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/global/{globalSkillId}", new
        {
            action = "trust",
            version = 1,
            hash = promotedSkill.GetProperty("hash").GetString(),
        }, HttpStatusCode.OK);
        var betaSkill = await automation.GetSkillAsync(projectB, "promo_skill", "plan", "claudeCode");
        Assert.NotNull(betaSkill);
        Assert.Contains("Version one rules.", betaSkill.Body, StringComparison.Ordinal);

        // Update & trust Alpha's project skill, then promote again -> overwrites trusted global skill and REVOKES trust!
        var updatedAlphaSkill = await SaveProjectRuleAsync(ctx, projectA,
            SkillRule("promo_skill", "# Promo Skill\nVersion two rules.", step: "plan", provider: "claudeCode"),
            trust: true);
        var repromotedSkill = await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/{updatedAlphaSkill.GetProperty("id").GetString()}/promote",
            expected: HttpStatusCode.OK);
        Assert.Equal(globalSkillId, repromotedSkill.GetProperty("id").GetString());
        Assert.Equal(2, repromotedSkill.GetProperty("version").GetInt64());
        Assert.False(repromotedSkill.GetProperty("enabled").GetBoolean());
        Assert.False(repromotedSkill.GetProperty("trusted").GetBoolean());
        Assert.Null(await automation.GetSkillAsync(projectB, "promo_skill", "plan", "claudeCode"));

        // Promote trusted project hook -> untrusted global hook does not fire in Beta until explicitly trusted.
        var promotedHook = await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/{alphaHookId}/promote", expected: HttpStatusCode.OK);
        var globalHookId = promotedHook.GetProperty("id").GetString()!;
        Assert.False(promotedHook.GetProperty("enabled").GetBoolean());
        Assert.False(promotedHook.GetProperty("trusted").GetBoolean());
        Assert.True(promotedHook.GetProperty("rule").GetProperty("global").GetBoolean());

        Assert.Null(await automation.FireAsync("BeforeStepStart", new AutomationContext(projectB, "ABC-10", repoB.Path, "plan")));
        Assert.Empty((await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectB}/automation")).GetProperty("runs").EnumerateArray());

        await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/global/{globalHookId}", new
        {
            action = "trust",
            version = promotedHook.GetProperty("version").GetInt64(),
            hash = promotedHook.GetProperty("hash").GetString(),
        }, HttpStatusCode.OK);
        Assert.Null(await automation.FireAsync("BeforeStepStart", new AutomationContext(projectB, "ABC-10", repoB.Path, "plan")));
        var betaHookRun = Assert.Single((await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectB}/automation")).GetProperty("runs").EnumerateArray());
        Assert.Equal("passed", betaHookRun.GetProperty("status").GetString());
        Assert.Contains("promoted-hook", betaHookRun.GetProperty("output").GetString(), StringComparison.Ordinal);

        // Error cases: already-global -> 400, MCP -> 400, unknown -> 404.
        await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/{globalSkillId}/promote", expected: HttpStatusCode.BadRequest);
        var mcpRule = await SaveProjectRuleAsync(ctx, projectA, McpRule("getOrders"), trust: true);
        await ctx.JsonAsync(HttpMethod.Post, $"/api/agent-config/{mcpRule.GetProperty("id").GetString()}/promote", expected: HttpStatusCode.BadRequest);
        await ctx.JsonAsync(HttpMethod.Post, "/api/agent-config/unknown-rule/promote", expected: HttpStatusCode.NotFound);
    }
}
