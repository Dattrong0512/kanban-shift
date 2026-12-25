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

/// <summary>D38: who is in a team, where it is stored, and which agent runs a step.</summary>
public sealed class TeamSettingsTests
{
    private static readonly AgentCapabilities Full = new(SteeringMode.Queued, true, true, true, true);

    private static readonly AgentChoiceDto Claude = new(ProviderKind.ClaudeCode, null, null, null);

    private static readonly object Explain = new
    {
        match = "Current step: Explain.",
        structured = new { summary = "Sign-in form.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() },
    };

    private static TeamDto? Validate(TeamDto? team) => TeamSettings.Validate(team, _ => Full);

    private static TeamDto With(params TeamWorkerDto[] workers) => TeamSettings.Empty with { Workers = workers };

    [Fact]
    public void The_largest_team_is_valid_and_its_values_are_trimmed()
    {
        var team = Validate(new TeamDto(
            new AgentChoiceDto(ProviderKind.Codex, " work ", " gpt-6.2-sol ", " high "),
            [.. Enumerable.Range(1, 4).Select(i => new TeamWorkerDto($" Worker {i} ", Claude))],
            " Logic ",
            [new TeamReviewerDto(new string('x', 60), Claude), new TeamReviewerDto("Security", Claude with { Model = " " })],
            Claude,
            Claude))!;

        Assert.Equal(new AgentChoiceDto(ProviderKind.Codex, "work", "gpt-6.2-sol", "high"), team.Planner);
        Assert.Equal(["Worker 1", "Worker 2", "Worker 3", "Worker 4"], team.Workers.Select(w => w.Label));
        Assert.Equal("Logic", team.ReviewFocus);
        Assert.Null(team.ExtraReviewers[1].Agent.Model);

        var stored = TeamSettings.Parse(TeamSettings.ToJson(team))!;
        Assert.Equal(TeamSettings.ToJson(team), TeamSettings.ToJson(stored));
    }

    [Fact]
    public void Too_many_agents_or_unusable_names_are_refused()
    {
        TeamDto[] invalid =
        [
            With([.. Enumerable.Range(1, 5).Select(i => new TeamWorkerDto("Worker " + i, Claude))]),
            TeamSettings.Empty with { ExtraReviewers = [.. Enumerable.Range(1, 3).Select(i => new TeamReviewerDto("Focus " + i, Claude))] },
            With(new TeamWorkerDto("  ", Claude)),
            With(new TeamWorkerDto(new string('x', 61), Claude)),
            With(new TeamWorkerDto("line\nbreak", Claude)),
            With(new TeamWorkerDto("API", Claude), new TeamWorkerDto("api ", Claude)),
            With(new TeamWorkerDto("API", null!)),
            With(new TeamWorkerDto("API", Claude with { Provider = (ProviderKind)99 })),
            With(new TeamWorkerDto("API", Claude with { Model = "--config=x" })),
            With(new TeamWorkerDto("API", Claude with { Effort = "--danger" })),
            TeamSettings.Empty with { ExtraReviewers = [new TeamReviewerDto("", Claude)] },
            TeamSettings.Empty with { ReviewFocus = new string('x', 61), ExtraReviewers = [new TeamReviewerDto("Security", Claude)] },
        ];

        Assert.All(invalid, team => Assert.Equal("invalid_team", Assert.Throws<WorkflowException>(() => Validate(team)).Code));
    }

    [Fact]
    public void Each_role_needs_a_provider_that_can_do_it()
    {
        TeamDto? For(AgentCapabilities can, Func<TeamDto, TeamDto> pick) => TeamSettings.Validate(pick(TeamSettings.Empty), _ => can);
        Func<TeamDto, TeamDto> worker = t => t with { Workers = [new TeamWorkerDto("API", Claude)] };
        Func<TeamDto, TeamDto> reviewer = t => t with { ExtraReviewers = [new TeamReviewerDto("Security", Claude)] };
        Func<TeamDto, TeamDto> evidence = t => t with { Evidence = Claude };

        Assert.NotNull(For(Full with { ApprovalRequests = false }, reviewer));
        Assert.NotNull(For(Full with { ReadOnly = false }, worker));
        foreach (var (can, pick) in new[]
                 {
                     (Full with { ApprovalRequests = false }, worker),
                     (Full with { ReadOnly = false }, reviewer),
                     (Full with { ApprovalRequests = false }, evidence),
                     (Full with { NativeStructuredOutput = false }, worker),
                     (Full with { BlockedReason = "Update the CLI first." }, reviewer),
                 })
        {
            Assert.Equal("invalid_team", Assert.Throws<WorkflowException>(() => For(can, pick)).Code);
        }
    }

    [Fact]
    public void A_team_without_any_choice_is_no_team()
    {
        Assert.Null(Validate(null));
        Assert.Null(Validate(TeamSettings.Empty));
        Assert.Null(Validate(TeamSettings.Empty with { ReviewFocus = "Logic" }));
        Assert.Null(Validate(new TeamDto(null, null!, null, null!, null, null)));
        Assert.Null(TeamSettings.Parse(null));
        Assert.Null(TeamSettings.Parse("not json"));
        Assert.Null(TeamSettings.Parse("""{"workers":[],"extraReviewers":[]}"""));
    }

    [Fact]
    public void Reviewers_can_be_told_apart_by_name()
    {
        var alone = Assert.Single(TeamSettings.Reviewers(null, Claude));
        Assert.Equal((1, "Logic and correctness"), (alone.Position, alone.Name));

        var team = TeamSettings.Empty with
        {
            ReviewFocus = "Security",
            ExtraReviewers = [new TeamReviewerDto("security", Claude), new TeamReviewerDto("Tests", Claude)],
        };
        Assert.Equal(["Security", "security (2)", "Tests"], TeamSettings.Reviewers(team, Claude).Select(r => r.Name));
        Assert.Equal(["Security", "security", "Tests"], TeamSettings.Reviewers(team, Claude).Select(r => r.Focus));
    }

    [Fact]
    public async Task New_tickets_start_with_the_default_team_of_the_project()
    {
        await using var env = await SessionsTests.SetupAsync(tickets: 4, description: WithAc);
        Script(env.Claude, Explain);
        var url = $"/api/projects/{env.ProjectId}/workflow-team";
        var none = await env.Ctx.JsonAsync(HttpMethod.Get, url);
        Assert.Equal((0, 0, JsonValueKind.Null), (none.GetProperty("workers").GetArrayLength(), none.GetProperty("extraReviewers").GetArrayLength(),
            none.GetProperty("planner").ValueKind));
        Assert.Equal(JsonValueKind.Null, (await GetAsync(env)).GetProperty("team").ValueKind);

        var team = TeamScript.Team(TeamScript.Workers("claudeCode", "codex"), [TeamScript.Reviewer("Security and edge cases", "codex")]);
        await env.Ctx.JsonAsync(HttpMethod.Put, "/api/projects/unknown/workflow-team", team, HttpStatusCode.NotFound);
        var refused = await env.Ctx.JsonAsync(HttpMethod.Put, url, TeamScript.Team(TeamScript.Workers([.. Enumerable.Repeat("codex", 5)])),
            HttpStatusCode.BadRequest);
        Assert.Equal("invalid_team", refused.GetProperty("code").GetString());
        await env.Ctx.JsonAsync(HttpMethod.Put, url, team);
        Assert.Equal(2, (await env.Ctx.JsonAsync(HttpMethod.Get, url)).GetProperty("workers").GetArrayLength());

        // Shown before the start, then copied: a later change of the default does not reach a started ticket.
        Assert.Equal(2, (await GetAsync(env)).GetProperty("team").GetProperty("workers").GetArrayLength());
        await StartAsync(env);
        await TeamScript.StartAsync(env, TeamScript.Team(), "explain", ticket: 1);
        await TeamScript.StartAsync(env, TeamScript.Team(TeamScript.Workers("codex")), "explain", ticket: 2);
        await env.Ctx.JsonAsync(HttpMethod.Put, url, TeamScript.Team());
        Assert.Equal(0, (await env.Ctx.JsonAsync(HttpMethod.Get, url)).GetProperty("workers").GetArrayLength());

        var own = (await GetAsync(env)).GetProperty("team");
        Assert.Equal(["Worker 1", "Worker 2"], own.GetProperty("workers").EnumerateArray().Select(w => w.GetProperty("label").GetString()));
        Assert.Equal("codex", own.GetProperty("extraReviewers")[0].GetProperty("agent").GetProperty("provider").GetString());
        Assert.Equal(JsonValueKind.Null, (await GetAsync(env, 1)).GetProperty("team").ValueKind);
        Assert.Equal(1, (await GetAsync(env, 2)).GetProperty("team").GetProperty("workers").GetArrayLength());

        // A default can become unusable after it was saved. The message says where the team comes from, and a picked team still works.
        await env.Ctx.F.App.Services.GetRequiredService<IAppSettings>().SetValueAsync("project_workflow_team:" + env.ProjectId,
            """{"workers":[{"label":" ","agent":{"provider":"codex"}}]}""");
        var unusable = await TeamScript.StartAsync(env, null, "explain", ticket: 3, expected: HttpStatusCode.BadRequest);
        Assert.Equal("invalid_team", unusable.GetProperty("code").GetString());
        Assert.StartsWith("The project's default team cannot be used. Each worker needs a name", unusable.GetProperty("error").GetString(), StringComparison.Ordinal);
        await TeamScript.StartAsync(env, TeamScript.Team(), "explain", ticket: 3);
    }

    [Fact]
    public async Task The_team_of_a_ticket_changes_only_between_its_steps()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, new { match = "Current step: Explain.", waitFor = "go", structured = new { summary = "S", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } });
        var url = $"/api/tickets/{env.Tickets[0]}/workflow/team";
        var team = TeamScript.Team(TeamScript.Workers("codex"));
        Assert.Equal("not_started", (await env.Ctx.JsonAsync(HttpMethod.Put, url, team, HttpStatusCode.Conflict)).GetProperty("code").GetString());

        await StartAsync(env);
        Assert.Equal("step_running", (await env.Ctx.JsonAsync(HttpMethod.Put, url, team, HttpStatusCode.Conflict)).GetProperty("code").GetString());
        env.Claude.Release("go");
        await WaitAsync(env, "explain/idle");

        var before = await EventsAsync(env);
        Assert.Equal("invalid_team", (await env.Ctx.JsonAsync(HttpMethod.Put, url, TeamScript.Team(TeamScript.Workers([.. Enumerable.Repeat("codex", 5)])),
            HttpStatusCode.BadRequest)).GetProperty("code").GetString());
        var changed = await env.Ctx.JsonAsync(HttpMethod.Put, url, team);
        Assert.Equal("Worker 1", changed.GetProperty("team").GetProperty("workers")[0].GetProperty("label").GetString());
        await env.Ctx.JsonAsync(HttpMethod.Put, url, team);

        // One change, announced on its own channel: other modules act on WorkflowChanged.
        Assert.Equal(["WorkflowTeamChanged"], (await EventsAsync(env)).Skip(before.Count));

        await env.Ctx.JsonAsync(HttpMethod.Put, url, TeamScript.Team());
        Assert.Equal(JsonValueKind.Null, (await GetAsync(env)).GetProperty("team").ValueKind);
    }

    [Fact]
    public async Task The_planner_explains_and_plans_and_the_coding_agent_implements()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Codex, Explain, new { match = "Current step: Plan.", structured = Plan });
        Script(env.Claude,
            new { match = "Current step: PlanReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            TeamScript.Finish());
        await TeamScript.StartAsync(env, TeamScript.Team(planner: TeamScript.Agent("codex", "gpt-6.2-mini", "low")), "explain");
        await MoveToPlanAfterExplainAsync(env);
        await WaitAsync(env, "testing/blocked");

        Assert.Equal(["explain codex gpt-6.2-mini low planner", "plan codex gpt-6.2-mini low planner", "planReview claudeCode sonnet  reviewer", "implement claudeCode sonnet  lead"],
            (await StepSessionsAsync(env)).Select(s => $"{s.Step} {s.Provider} {s.Model} {s.Effort} {s.Role}"));
    }

    [Fact]
    public async Task Another_planner_starts_a_new_session_instead_of_continuing_the_old_one()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Codex, Explain);
        await TeamScript.StartAsync(env, TeamScript.Team(planner: TeamScript.Agent("codex", "gpt-6.2-mini", "low")), "explain");
        await WaitAsync(env, "explain/idle");
        await ExplainAgainAsync(env);
        await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{env.Tickets[0]}/workflow/team",
            TeamScript.Team(planner: TeamScript.Agent("codex", "gpt-6.2-sol", "low")));
        await ExplainAgainAsync(env);

        var sessions = await StepSessionsAsync(env);
        Assert.Equal(["gpt-6.2-mini", "gpt-6.2-mini", "gpt-6.2-sol"], sessions.Select(s => s.Model));
        Assert.Equal(sessions[0].Session, sessions[1].Session);
        Assert.NotEqual(sessions[1].Session, sessions[2].Session);
    }

    private static async Task ExplainAgainAsync(SessionsTests.Env env)
    {
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/runStep");
        await WaitAsync(env, "explain/idle");
    }

    private sealed record StepSession(string Step, string Session, string Provider, string? Model, string? Effort, string? Role);

    private static async Task<List<StepSession>> StepSessionsAsync(SessionsTests.Env env)
    {
        await using var c = await env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>().OpenReadAsync();
        return [.. await c.QueryAsync<StepSession>(
            """
            SELECT r.step AS Step, s.id AS Session, s.provider_kind AS Provider, s.model AS Model, s.effort AS Effort, s.agent_role AS Role
            FROM step_runs r JOIN agent_sessions s ON s.id = r.session_id WHERE r.ticket_id = @ticketId ORDER BY r.rowid
            """, new { ticketId = env.Tickets[0] })];
    }

    private static async Task<List<string>> EventsAsync(SessionsTests.Env env)
    {
        await using var c = await env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>().OpenReadAsync();
        return [.. await c.QueryAsync<string>("SELECT type FROM events WHERE type LIKE 'Workflow%' AND ticket_id = @ticketId ORDER BY rowid",
            new { ticketId = env.Tickets[0] })];
    }
}
