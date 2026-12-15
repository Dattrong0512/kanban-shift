using System.Net;
using KanbanShift.Modules.Automation;
using KanbanShift.Modules.Automation.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

public sealed class AutomationTest
{
    private static Rule Hook(string body) => new("hook", "preflight", body, "BeforeStepStart", "*", "*", 1, 5, true, false, false);

    [Fact]
    public async Task Repository_hook_revokes_trust_when_script_changes()
    {
        await using var env = await SessionsTests.SetupAsync();
        var dir = Directory.CreateDirectory(Path.Combine(env.Repo.Path, ".kanbanshift")).FullName;
        var script = Path.Combine(dir, "check.cmd");
        await File.WriteAllTextAsync(script, "echo ok");
        await File.WriteAllTextAsync(Path.Combine(dir, "hooks.json"),
            """[{"name":"check","event":"BeforeStepStart","script":true}]""");
        var path = $"/api/projects/{env.ProjectId}/automation";
        var state = await env.Ctx.JsonAsync(HttpMethod.Get, path);
        Assert.Empty(state.GetProperty("rules").EnumerateArray());
        var suggestion = Assert.Single(state.GetProperty("suggestions").EnumerateArray());
        Assert.Equal("echo ok", suggestion.GetProperty("body").GetString());
        await env.Ctx.JsonAsync(HttpMethod.Put, path, suggestion, HttpStatusCode.NoContent);
        await TrustAsync(env, path);
        await File.WriteAllTextAsync(script, "echo changed");
        var service = env.Ctx.F.App.Services.GetRequiredService<IAutomation>();
        await service.FireAsync("BeforeStepStart", new AutomationContext(env.ProjectId, env.Tickets[0], env.Repo.Path, "explain"));
        state = await env.Ctx.JsonAsync(HttpMethod.Get, path);
        Assert.Empty(state.GetProperty("runs").EnumerateArray());
        Assert.False(state.GetProperty("rules")[0].GetProperty("trusted").GetBoolean());
        await env.Ctx.JsonAsync(HttpMethod.Put, path, suggestion, HttpStatusCode.BadRequest);
        await File.WriteAllTextAsync(script, "echo ok");
        state = await env.Ctx.JsonAsync(HttpMethod.Get, path);
        Assert.False(state.GetProperty("rules")[0].GetProperty("enabled").GetBoolean());
    }

    private static async Task TrustAsync(SessionsTests.Env env, string path)
    {
        var state = await env.Ctx.JsonAsync(HttpMethod.Get, path);
        var row = Assert.Single(state.GetProperty("rules").EnumerateArray());
        var version = row.GetProperty("version").GetInt32();
        var url = path + "/" + row.GetProperty("id").GetString();
        await env.Ctx.JsonAsync(HttpMethod.Post, url, new { action = "trust", version, hash = "wrong" }, HttpStatusCode.Conflict);
        await env.Ctx.JsonAsync(HttpMethod.Post, url, new { action = "trust", version, hash = row.GetProperty("hash").GetString() }, HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Automation_requires_trust_rechecks_edits_and_blocks_on_before_failure()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        var path = $"/api/projects/{env.ProjectId}/automation";
        var service = env.Ctx.F.App.Services.GetRequiredService<IAutomation>();
        var context = new AutomationContext(env.ProjectId, env.Tickets[0], env.Repo.Path, "explain");
        await env.Ctx.JsonAsync(HttpMethod.Put, path, Hook("git push origin main"), HttpStatusCode.BadRequest);
        await env.Ctx.JsonAsync(HttpMethod.Put, path, Hook("echo approved"), HttpStatusCode.NoContent);
        Assert.Null(await service.FireAsync("BeforeStepStart", context));
        Assert.Empty((await env.Ctx.JsonAsync(HttpMethod.Get, path)).GetProperty("runs").EnumerateArray());
        await TrustAsync(env, path);
        Assert.Null(await service.FireAsync("BeforeStepStart", context));
        var run = Assert.Single((await env.Ctx.JsonAsync(HttpMethod.Get, path)).GetProperty("runs").EnumerateArray());
        Assert.Equal("passed", run.GetProperty("status").GetString());
        Assert.Contains("approved", run.GetProperty("output").GetString(), StringComparison.Ordinal);
        await env.Ctx.JsonAsync(HttpMethod.Put, path, Hook("git rev-parse --verify nonexistent-ref"), HttpStatusCode.NoContent);
        Assert.Null(await service.FireAsync("BeforeStepStart", context));
        Assert.Single((await env.Ctx.JsonAsync(HttpMethod.Get, path)).GetProperty("runs").EnumerateArray());
        await TrustAsync(env, path);
        await WorkflowTests.StartAsync(env);
        var blocked = await WorkflowTests.WaitAsync(env, "explain/blocked");
        Assert.Equal("hookFailed", blocked.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Automation_limits_skills_and_project_read_tools_by_grant()
    {
        await using var env = await SessionsTests.SetupAsync();
        var path = $"/api/projects/{env.ProjectId}/automation";
        var service = env.Ctx.F.App.Services.GetRequiredService<IAutomation>();
        var skill = Hook("Use the house style") with { Kind = "skill", Step = "plan", Provider = "codex", Blocking = false };
        await env.Ctx.JsonAsync(HttpMethod.Put, path, skill, HttpStatusCode.NoContent);
        await TrustAsync(env, path);
        Assert.Contains("house style", await service.SkillsAsync(env.ProjectId, "plan", "codex"), StringComparison.Ordinal);
        Assert.Empty(await service.SkillsAsync(env.ProjectId, "implement", "codex"));
        Assert.Empty(await service.SkillsAsync("other", "plan", "codex"));
        var tool = skill with { Kind = "mcp", Name = "executeWrite", Body = "https://example.invalid/mcp" };
        await env.Ctx.JsonAsync(HttpMethod.Put, path, tool, HttpStatusCode.BadRequest);
        await env.Ctx.JsonAsync(HttpMethod.Put, path, tool with { Name = "getInfo" }, HttpStatusCode.NoContent);
        var rules = (await env.Ctx.JsonAsync(HttpMethod.Get, path)).GetProperty("rules").EnumerateArray();
        var row = rules.Single(x => x.GetProperty("rule").GetProperty("kind").GetString() == "mcp");
        await env.Ctx.JsonAsync(HttpMethod.Post, path + "/" + row.GetProperty("id").GetString(),
            new { action = "trust", version = 1, hash = row.GetProperty("hash").GetString() }, HttpStatusCode.NoContent);
        Assert.Equal(["getInfo"], await service.ReadToolsAsync(env.ProjectId, default));
        Assert.Empty(await service.ReadToolsAsync("other", default));
        Assert.Null(await service.CallAsync("other", "getInfo", new Dictionary<string, object?>(), default));
    }
}
