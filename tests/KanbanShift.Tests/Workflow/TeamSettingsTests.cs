using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.Team;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>D38: how many agents work on a step, who they are and where that is stored.</summary>
public sealed class TeamSettingsTests
{
    private static readonly AgentCapabilities Full = new(SteeringMode.Queued, true, true, true, true);

    private static readonly AgentChoiceDto Claude = new(ProviderKind.ClaudeCode, null, null, null);

    private static readonly StepTeamDto Auto = new(TeamModes.MultiAgent, WorkerSelections.Auto, 2, []);

    private static object Explain(string? waitFor = null) => new
    {
        match = "Current step: Explain.",
        waitFor,
        structured = new { summary = "Sign-in form.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() },
    };

    private static TeamDto Validate(TeamDto? team, AgentCapabilities? can = null) => TeamSettings.Validate(team, _ => can ?? Full);

    private static StepTeamDto Manual(params AgentChoiceDto[] workers) => new(TeamModes.MultiAgent, WorkerSelections.Manual, 2, workers);

    [Fact]
    public void A_ticket_without_a_choice_has_one_agent_per_step_and_two_workers_when_it_gets_a_team()
    {
        foreach (var team in new[] { Validate(null), Validate(new TeamDto(null!, null!)), TeamSettings.Parse(null), TeamSettings.Parse("not json"), TeamSettings.Parse("{}") })
        {
            Assert.Equal((0, 0), (team.Implementation.Limit(), team.CodeReview.Limit()));
            Assert.Equal(2, (team.Implementation with { Mode = TeamModes.MultiAgent }).Limit());
        }

        // Settings of the first version of teams, which nobody released, count as none.
        Assert.Equal(0, TeamSettings.Parse("""{"workers":[{"label":"API"}],"extraReviewers":[]}""").Implementation.Limit());
    }

    [Fact]
    public void Implementation_and_review_are_independent_and_hidden_choices_are_kept()
    {
        var workers = Manual([.. Enumerable.Repeat(new AgentChoiceDto(ProviderKind.Codex, " work ", " gpt-6.2-sol ", " high "), 10)]);
        var team = Validate(new TeamDto(workers, workers with { Mode = TeamModes.SingleAgent, Selection = WorkerSelections.Auto, MaxWorkers = 10 }));

        Assert.Equal((10, 0), (team.Implementation.Limit(), team.CodeReview.Limit()));
        Assert.All(team.Implementation.Workers, w => Assert.Equal(new AgentChoiceDto(ProviderKind.Codex, "work", "gpt-6.2-sol", "high"), w));

        // Back to several agents and to manual: the list is still there.
        Assert.Equal((10, 10), (team.CodeReview.Workers.Count, (team.CodeReview with { Mode = TeamModes.MultiAgent }).Limit()));
        Assert.Equal(TeamSettings.ToJson(team), TeamSettings.ToJson(TeamSettings.Parse(TeamSettings.ToJson(team))));
    }

    [Fact]
    public void Teams_that_cannot_work_are_refused()
    {
        StepTeamDto[] invalid =
        [
            Auto with { MaxWorkers = 0 }, Auto with { MaxWorkers = 11 }, Auto with { Mode = "swarm" }, Auto with { Selection = "random" }, Manual(),
            Manual([.. Enumerable.Repeat(Claude, 11)]), Manual(Claude with { Provider = (ProviderKind)99 }), Manual(Claude with { Model = "--config=x" }),
            Manual(Claude with { Effort = "--danger" }), Manual([null!]),
        ];
        Assert.All(invalid, step => Assert.Equal("invalid_team", Assert.Throws<WorkflowException>(() => Validate(new TeamDto(step, Auto))).Code));
        Assert.All(invalid, step => Assert.Equal("invalid_team", Assert.Throws<WorkflowException>(() => Validate(new TeamDto(Auto, step))).Code));
    }

    [Fact]
    public void Each_worker_needs_a_provider_that_can_do_its_step()
    {
        var implement = new TeamDto(Manual(Claude), Auto);
        var review = new TeamDto(Auto, Manual(Claude));
        Assert.NotNull(Validate(review, Full with { ApprovalRequests = false }));
        Assert.NotNull(Validate(implement, Full with { ReadOnly = false }));
        foreach (var (can, team) in new[]
                 {
                     (Full with { ApprovalRequests = false }, implement), (Full with { ReadOnly = false }, review), (Full with { NativeStructuredOutput = false }, implement),
                     (Full with { BlockedReason = "Update the CLI first." }, review),
                 })
        {
            Assert.Equal("invalid_team", Assert.Throws<WorkflowException>(() => Validate(team, can)).Code);
        }
    }

    [Fact]
    public void Only_models_and_efforts_that_the_cli_lists_can_be_chosen()
    {
        ModelDto[] models =
        [
            new("opus", "Opus", true, ["low", "high"], ResolvedId: "claude-opus-5-6"),
            new("haiku", "Haiku", false, [], ResolvedId: "claude-haiku-5-5"),
        ];
        var status = new ProviderStatusDto(ProviderKind.ClaudeCode, "Claude Code", true, "claude.exe", false, "2", "2", true, null!, models, [], "claude", "", null, null, null, null);
        string? Problem(string? model, string? effort) => AgentChoices.ModelProblem(status, new AgentChoiceDto(ProviderKind.ClaudeCode, null, model, effort));

        Assert.Null(Problem(null, "high"));
        Assert.Null(Problem("opus[1m]", "low"));
        Assert.Null(Problem("claude-opus-5-6", null));
        Assert.Null(Problem("haiku", "max"));
        Assert.Contains("does not support the reasoning effort max", Problem("opus", "max"), StringComparison.Ordinal);
        Assert.Contains("does not offer the model gpt-6.2-sol", Problem("gpt-6.2-sol", null), StringComparison.Ordinal);
    }

    [Fact]
    public async Task New_tickets_start_with_the_default_team_of_the_project()
    {
        await using var env = await SessionsTests.SetupAsync(tickets: 4, description: WithAc);
        Script(env.Claude, Explain());
        var url = $"/api/projects/{env.ProjectId}/workflow-team";
        Assert.Equal("single", (await env.Ctx.JsonAsync(HttpMethod.Get, url)).GetProperty("implementation").GetProperty("mode").GetString());

        var team = TeamScript.Team(TeamScript.Manual("claudeCode", "codex"), TeamScript.Auto(5));
        await env.Ctx.JsonAsync(HttpMethod.Put, "/api/projects/unknown/workflow-team", team, HttpStatusCode.NotFound);
        var refused = await env.Ctx.JsonAsync(HttpMethod.Put, url, TeamScript.Team(TeamScript.Auto(11)), HttpStatusCode.BadRequest);
        Assert.Equal("invalid_team", refused.GetProperty("code").GetString());
        await env.Ctx.JsonAsync(HttpMethod.Put, url, team);
        Assert.Equal(5, (await env.Ctx.JsonAsync(HttpMethod.Get, url)).GetProperty("codeReview").GetProperty("maxWorkers").GetInt32());

        // Shown before the start, then copied: a later change of the default does not reach a started ticket.
        Assert.Equal(2, Workers(await GetAsync(env)));
        await StartAsync(env);
        await TeamScript.StartAsync(env, TeamScript.Team(), "explain", ticket: 1);
        await TeamScript.StartAsync(env, TeamScript.Team(TeamScript.Manual("codex")), "explain", ticket: 2);
        await env.Ctx.JsonAsync(HttpMethod.Put, url, TeamScript.Team());
        Assert.Equal((2, 0, 1), (Workers(await GetAsync(env)), Workers(await GetAsync(env, 1)), Workers(await GetAsync(env, 2))));

        // A default can become unusable after it was saved. The message says where the team comes from, and a picked team still works.
        await env.Ctx.F.App.Services.GetRequiredService<IAppSettings>().SetValueAsync("project_workflow_team:" + env.ProjectId,
            """{"implementation":{"mode":"multi","selection":"manual","maxWorkers":2,"workers":[]}}""");
        var unusable = await TeamScript.StartAsync(env, null, "explain", ticket: 3, expected: HttpStatusCode.BadRequest);
        Assert.Equal("invalid_team", unusable.GetProperty("code").GetString());
        Assert.StartsWith("The project's default team cannot be used. Implementation: add a worker", unusable.GetProperty("error").GetString(), StringComparison.Ordinal);
        await TeamScript.StartAsync(env, TeamScript.Team(), "explain", ticket: 3);
    }

    [Fact]
    public async Task Models_saved_for_a_project_stay_when_a_ticket_picks_others()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Codex, Explain());
        var url = $"/api/projects/{env.ProjectId}/workflow-defaults";
        object Defaults(string effort) => new
        {
            codeProvider = "claudeCode",
            codeModel = "opus",
            codeEffort = effort,
            reviewProvider = "codex",
            reviewEffort = "low",
        };
        await env.Ctx.JsonAsync(HttpMethod.Put, "/api/projects/unknown/workflow-defaults", Defaults("high"), HttpStatusCode.NotFound);
        Assert.Equal("invalid_team", (await env.Ctx.JsonAsync(HttpMethod.Put, url, Defaults("very high"), HttpStatusCode.BadRequest)).GetProperty("code").GetString());
        await env.Ctx.JsonAsync(HttpMethod.Put, url, Defaults("high"));

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/start", new
        {
            workspaceMode = "worktree",
            reuseExisting = false,
            codeProvider = "codex",
            codeEffort = "medium",
        });

        var kept = await env.Ctx.JsonAsync(HttpMethod.Get, url);
        Assert.Equal(("claudeCode", "opus", "high"), (kept.GetProperty("codeProvider").GetString(), kept.GetProperty("codeModel").GetString(), kept.GetProperty("codeEffort").GetString()));
        Assert.Equal(("codex", null, "low"), (kept.GetProperty("reviewProvider").GetString(), kept.GetProperty("reviewModel").GetString(), kept.GetProperty("reviewEffort").GetString()));
    }

    [Fact]
    public async Task The_team_of_a_step_changes_until_that_step_starts()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, Explain("explain"), TeamScript.Finish(waitFor: "implement"));
        var url = $"/api/tickets/{env.Tickets[0]}/workflow/team";
        var team = TeamScript.Team(codeReview: TeamScript.Manual("codex"));
        Assert.Equal("not_started", (await env.Ctx.JsonAsync(HttpMethod.Put, url, team, HttpStatusCode.Conflict)).GetProperty("code").GetString());

        // Explain runs, and the team is for a later step.
        await StartAsync(env);
        Assert.Equal("multi", (await env.Ctx.JsonAsync(HttpMethod.Put, url, team)).GetProperty("team").GetProperty("codeReview").GetProperty("mode").GetString());
        env.Claude.Release("explain");
        await WaitAsync(env, "explain/idle");

        var before = await EventsAsync(env);
        await env.Ctx.JsonAsync(HttpMethod.Put, url, TeamScript.Team(TeamScript.Auto(0)), HttpStatusCode.BadRequest);
        await env.Ctx.JsonAsync(HttpMethod.Put, url, TeamScript.Team());
        await env.Ctx.JsonAsync(HttpMethod.Put, url, TeamScript.Team());

        // One change, announced on its own channel: other modules act on WorkflowChanged.
        Assert.Equal(["WorkflowTeamChanged"], (await EventsAsync(env)).Skip(before.Count));

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/drag", new { column = "implement", skip = true });
        await WaitAsync(env, "implement/running");
        var running = await env.Ctx.JsonAsync(HttpMethod.Put, url, TeamScript.Team(TeamScript.Auto()), HttpStatusCode.Conflict);
        Assert.Equal("step_running", running.GetProperty("code").GetString());
        await env.Ctx.JsonAsync(HttpMethod.Put, url, team);
        env.Claude.Release("implement");
        await WaitAsync(env, "testing/blocked");
    }

    private static int Workers(JsonElement w) => w.GetProperty("team").GetProperty("implementation").GetProperty("workers").GetArrayLength();

    private static async Task<List<string>> EventsAsync(SessionsTests.Env env)
    {
        await using var c = await env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>().OpenReadAsync();
        return [.. await c.QueryAsync<string>("SELECT type FROM events WHERE type LIKE 'Workflow%' AND ticket_id = @ticketId ORDER BY rowid",
            new { ticketId = env.Tickets[0] })];
    }
}
