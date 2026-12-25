using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow.Team;

/// <summary>
/// A step that is about to start: everything the engine read before a run exists. A team can start the step itself from here, or change what the
/// step's own agent is told and what is stored with its run.
/// </summary>
internal sealed class StepStart
{
    public required WorkflowEngine.Row Row { get; init; }

    public required TicketDetailDto Ticket { get; init; }

    public required int Revision { get; init; }

    public required StepSpec Spec { get; init; }

    /// <summary>The agent of the step: the Lead, or the reviewer that leads the review.</summary>
    public required AgentChoiceDto Agent { get; init; }

    public required TeamDto Team { get; init; }

    /// <summary>The plan the step works from. Null when the user skipped it.</summary>
    public required PlanDto? Plan { get; init; }

    public required string? Note { get; init; }

    public required IReadOnlyList<FindingThreadDto> OpenFindings { get; init; }

    /// <summary>What the brief is made of. A team adds its own part here.</summary>
    public required BriefInput Input { get; set; }

    /// <summary>One of <see cref="TeamPhases"/>, stored with the run. Null for a step without a team.</summary>
    public string? Phase { get; set; }

    public string? SnapshotCommit { get; set; }

    public TeamRunState? State { get; set; }

    /// <summary>Ids of agents of an earlier run whose work this run continues. They move to the new run in the transaction that stores it.</summary>
    public IReadOnlyList<string> MovedAgents { get; set; } = [];

    public string TicketId => Row.Ticket_Id;

    public Column Step => Spec.Step;

    /// <summary>The ticket's workspace. The engine checked that it exists before it made this object.</summary>
    public string Workspace => Row.Workspace_Path!;
}
