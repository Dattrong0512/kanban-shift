using KanbanShift.Infrastructure.Events;

namespace KanbanShift.Modules.Workflow.Team;

/// <summary>D38: Implement with a team of agents. The Lead divides the plan, workers do the parts, and the Lead completes the work.</summary>
internal sealed class TeamImplement
{
    /// <summary>
    /// Called for every start of Implement, also for a retry. True when the team took the start over or ended the step itself; false when the Lead
    /// works alone, with what this method changed in <paramref name="start"/>.
    /// </summary>
    public Task<bool> TryStartAsync(StepStart start, CancellationToken ct = default) => Task.FromResult(false);

    /// <summary>An event of the session of a split or worker. It can arrive twice, late, or after the run was stopped.</summary>
    public Task HandleAsync(StepAgentRow agent, EventEnvelope envelope, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>What the Lead still has to do before a team run can succeed, in words for the Lead; null when nothing is left.</summary>
    public Task<string?> FinishProblemAsync(string runId, CancellationToken ct = default) => Task.FromResult<string?>(null);

    /// <summary>A team run succeeded. Called in the background after the step moved on; it must not throw.</summary>
    public Task SucceededAsync(string ticketId, string runId) => Task.CompletedTask;

    /// <summary>The ticket's run was stopped and its sessions have ended. Called for every stopped run, also without a team; it must not throw.</summary>
    public Task StoppedAsync(string ticketId) => Task.CompletedTask;

    /// <summary>The app started again and team runs exist. Called in the background; it must not throw.</summary>
    public Task RecoverAsync(CancellationToken ct = default) => Task.CompletedTask;
}
