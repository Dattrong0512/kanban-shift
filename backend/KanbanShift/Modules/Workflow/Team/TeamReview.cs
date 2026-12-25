using KanbanShift.Infrastructure.Events;

namespace KanbanShift.Modules.Workflow.Team;

/// <summary>D38: Code Review with several reviewers at the same time. Their answers become one review.</summary>
internal sealed class TeamReview
{
    /// <summary>
    /// Called when a Code Review starts on a ticket with extra reviewers, also for a retry. True when the reviewers took the start over or the step
    /// ended; false when the first reviewer works alone, with what this method changed in <paramref name="start"/>.
    /// </summary>
    public Task<bool> TryStartAsync(StepStart start, CancellationToken ct = default) => Task.FromResult(false);

    /// <summary>An event of a reviewer's session. It can arrive twice, late, or after the run was stopped.</summary>
    public Task HandleAsync(StepAgentRow agent, EventEnvelope envelope, CancellationToken ct = default) => Task.CompletedTask;
}
