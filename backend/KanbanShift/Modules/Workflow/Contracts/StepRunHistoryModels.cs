namespace KanbanShift.Modules.Workflow.Contracts;

/// <summary>
/// One attempt of a workflow step that an agent session worked on. <paramref name="Attempt"/> counts the runs of this step for the same
/// request (revision), so every attempt above 1 repeats work: a fix after a failed test or review, or a retry.
/// </summary>
public sealed record StepRunSpan(string RunId, string TicketId, string Step, int Attempt, string SessionId, long StartedAt, long? EndedAt);

/// <summary>Which step attempts a session worked on, for modules that measure sessions. A resumed session can have several.</summary>
public interface IStepRunHistory
{
    Task<IReadOnlyList<StepRunSpan>> ListBySessionsAsync(IReadOnlyCollection<string> sessionIds, CancellationToken ct = default);
}
