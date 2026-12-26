using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.Team;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow;

/// <summary>D38: the team of a ticket, the default team of a project, and the places where a step hands over to its team.</summary>
internal sealed partial class WorkflowEngine
{
    private sealed record TeamRunRow(string Id, string Step, string? Phase, string? Team_State_Json);

    // The team classes need the engine themselves, so they are looked up when a step reaches them.
    private TeamImplement? ImplementTeam => services?.GetService<TeamImplement>();

    private TeamReview? ReviewTeam => services?.GetService<TeamReview>();

    private static string TeamKey(string projectId) => "project_workflow_team:" + projectId;

    // ================================================================ settings

    /// <summary>The team that new tickets of a project start with.</summary>
    public async Task<TeamDto> GetProjectTeamAsync(string projectId, CancellationToken ct = default) =>
        TeamSettings.Parse(appSettings is null ? null : await appSettings.GetValueAsync(TeamKey(projectId), ct).ConfigureAwait(false));

    public async Task<TeamDto> SaveProjectTeamAsync(string projectId, TeamDto team, CancellationToken ct = default)
    {
        _ = await projects.GetAsync(projectId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Project not found.");
        var valid = TeamSettings.Validate(team, agentLauncher.CapabilitiesOf);
        if (appSettings is not null)
        {
            await appSettings.SetValueAsync(TeamKey(projectId), TeamSettings.ToJson(valid), ct).ConfigureAwait(false);
        }

        return valid;
    }

    /// <summary>The provider, model and effort that new tickets of a project start with, as the user picked them in Settings.</summary>
    public async Task<ProjectWorkflowDefaultsDto> SaveProjectDefaultsAsync(string projectId, ProjectWorkflowDefaultsDto defaults, CancellationToken ct = default)
    {
        _ = await projects.GetAsync(projectId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Project not found.");
        var code = TeamSettings.Agent(new AgentChoiceDto(defaults.CodeProvider, defaults.CodeProfileId, defaults.CodeModel, defaults.CodeEffort),
            "Implementation", write: true, agentLauncher.CapabilitiesOf);
        // Without its own provider, the review works with the one of the implementation.
        var review = TeamSettings.Agent(new AgentChoiceDto(defaults.ReviewProvider ?? code.Provider, defaults.ReviewProfileId, defaults.ReviewModel, defaults.ReviewEffort),
            "Code Review", write: false, agentLauncher.CapabilitiesOf);
        var saved = new ProjectWorkflowDefaultsDto(code.Provider, code.ProfileId, defaults.ReviewProvider, defaults.ReviewProvider is null ? null : review.ProfileId,
            code.Model, code.Effort, review.Model, review.Effort)
        {
            Saved = true,
        };
        if (appSettings is not null)
        {
            await appSettings.SetValueAsync(ProjectDefaultsKey(projectId), JsonSerializer.Serialize(saved, EventEnvelope.Json), ct).ConfigureAwait(false);
        }

        return saved;
    }

    /// <summary>
    /// The team a ticket starts with: the picked one, or the project's default. A default was valid when it was saved, but a provider can be blocked
    /// since then, so the message says where the team comes from.
    /// </summary>
    private async Task<TeamDto> TeamForStartAsync(TeamDto? picked, string projectId, CancellationToken ct)
    {
        if (picked is not null)
        {
            return TeamSettings.Validate(picked, agentLauncher.CapabilitiesOf);
        }

        try
        {
            return TeamSettings.Validate(await GetProjectTeamAsync(projectId, ct).ConfigureAwait(false), agentLauncher.CapabilitiesOf);
        }
        catch (WorkflowException ex) when (ex.Code == "invalid_team")
        {
            throw new WorkflowException(ex.Code,
                $"The project's default team cannot be used. {ex.Message} Pick the agents for this ticket, or change the default team in Settings.");
        }
    }

    /// <summary>Changes the workers of a ticket. A step that runs keeps the agents it started with, so its own part cannot change until it ends.</summary>
    public async Task<WorkflowDto> UpdateTeamAsync(string ticketId, TeamDto team, CancellationToken ct = default)
    {
        var next = TeamSettings.Validate(team, agentLauncher.CapabilitiesOf);
        using var gateReference = _locks.Rent(ticketId);
        var gate = gateReference.Value;
        await RequestTiming.WaitForLockAsync(gate, ct).ConfigureAwait(false);
        try
        {
            var updated = await db.WriteAsync(async (c, tx) =>
            {
                var row = await ReadConfiguredAsync(c, tx, ticketId, ct).ConfigureAwait(false);
                var before = row.Team;
                if (TeamSettings.ToJson(before) == TeamSettings.ToJson(next))
                {
                    return false;
                }

                var running = row.Substate == "running" ? row.Col : null;
                if ((running == "implement" && !Same(before.Implementation, next.Implementation))
                    || (running == "codeReview" && !Same(before.CodeReview, next.CodeReview)))
                {
                    throw new WorkflowException("step_running", "This step is running. Change its agents when it has finished, or stop it first.");
                }

                await c.ExecuteAsync(new CommandDefinition(
                    "UPDATE ticket_workflow SET team_json = @team, updated_at = @now WHERE ticket_id = @ticketId", new
                    {
                        ticketId,
                        team = TeamSettings.ToJson(next),
                        now = Now(),
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                await StepAgents.AnnounceAsync(c, tx, ticketId, null, time.GetUtcNow()).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
            if (updated)
            {
                outbox.Notify();
            }
        }
        finally
        {
            gate.Release();
        }

        return (await GetAsync(ticketId, ct).ConfigureAwait(false))!;

        static bool Same(StepTeamDto a, StepTeamDto b) => JsonSerializer.Serialize(a, EventEnvelope.Json) == JsonSerializer.Serialize(b, EventEnvelope.Json);
    }

    // ================================================================ read side

    /// <summary>The latest run of this revision that used several agents. A run whose agents a retry took over no longer counts.</summary>
    private static async Task<TeamRunDto?> ReadTeamRunAsync(SqliteConnection c, string ticketId, int revision, CancellationToken ct)
    {
        var run = await c.QueryFirstOrDefaultAsync<TeamRunRow>(new CommandDefinition(
            """
            SELECT id, step, phase, team_state_json FROM step_runs
            WHERE ticket_id = @ticketId AND revision = @revision AND id IN (SELECT step_run_id FROM step_agents WHERE ticket_id = @ticketId)
            ORDER BY started_at DESC, rowid DESC LIMIT 1
            """, new
            {
                ticketId,
                revision,
            }, cancellationToken: ct)).ConfigureAwait(false);
        if (run is null)
        {
            return null;
        }

        var agents = await StepAgents.ListAsync(c, null, run.Id, ct).ConfigureAwait(false);
        var state = TeamRunState.Parse(run.Team_State_Json);
        var team = run.Step == "codeReview" ? state.Team?.CodeReview : state.Team?.Implementation;
        return new TeamRunDto(run.Id, ColumnOf(run.Step), run.Phase, [.. agents.Select(a => a.ToDto())], state.Conflicts, team?.Limit() ?? 0, state.Note);
    }

    // ================================================================ hand-over to the team classes

    /// <summary>
    /// Offers the start of a step to its team. False: the step's own agent starts as usual. When the team fails before it could end the step
    /// itself, the step is blocked here, because a step without an agent would look busy for ever.
    /// </summary>
    private async Task<bool> TryStartTeamAsync(StepStart start)
    {
        try
        {
            return start.Step switch
            {
                // Also for a single agent: the user can have changed the team while its work is not finished.
                Column.Implement when ImplementTeam is { } team => await team.TryStartAsync(start).ConfigureAwait(false),
                Column.CodeReview when start.Team.CodeReview.Mode == TeamModes.MultiAgent && ReviewTeam is { } team =>
                    await team.TryStartAsync(start).ConfigureAwait(false),
                _ => false,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "The agent team of ticket {Ticket} could not start {Step}.", start.TicketId, ColumnDb(start.Step));
            string? runId;
            await using (var c = await db.OpenReadAsync().ConfigureAwait(false))
            {
                runId = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                    "SELECT id FROM step_runs WHERE ticket_id = @ticketId AND status = 'running' LIMIT 1", new
                    {
                        ticketId = start.TicketId,
                    })).ConfigureAwait(false);
            }

            await CompleteAsync(start.TicketId, start.Step, start.Revision, runId, new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.StepFailed,
                "The agent team could not start. The log has the details.")).ConfigureAwait(false);
            return true;
        }
    }

    /// <summary>Gives a session event to the team the session belongs to. False when it belongs to no team.</summary>
    private async Task<bool> HandleTeamSessionAsync(string sessionId, EventEnvelope envelope, CancellationToken ct)
    {
        if (await stepAgents.FindBySessionAsync(sessionId, ct).ConfigureAwait(false) is not { } agent)
        {
            return false;
        }

        if (agent.IsRunning && services?.GetService<TeamSessions>() is { } team)
        {
            await team.HandleAsync(sessionId, envelope).ConfigureAwait(false);
        }

        return true;
    }

    private async Task TeamStoppedAsync(string ticketId)
    {
        if (ImplementTeam is { } team)
        {
            await team.StoppedAsync(ticketId).ConfigureAwait(false);
        }

        if (ReviewTeam is { } reviewers)
        {
            await reviewers.StoppedAsync(ticketId).ConfigureAwait(false);
        }
    }

    /// <summary>Lets the team tidy up after a crash. Nothing runs when no team ever implemented anything.</summary>
    private async Task RecoverTeamsAsync(CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var used = await c.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS(SELECT 1 FROM step_agents WHERE role <> 'reviewer')", cancellationToken: ct)).ConfigureAwait(false);
        if (used && ImplementTeam is { } team)
        {
            Track(Task.Run(() => team.RecoverAsync(CancellationToken.None), CancellationToken.None));
        }
    }
}
