using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Workflow.Contracts;

/// <summary>The agent of one role. A missing profile, model or effort means the default of that CLI.</summary>
public sealed record AgentChoiceDto(ProviderKind Provider, string? ProfileId, string? Model, string? Effort);

public static class TeamModes
{
    /// <summary>One agent does the whole step.</summary>
    public const string SingleAgent = "single";

    /// <summary>A Lead divides the work, and workers do the parts.</summary>
    public const string MultiAgent = "multi";
}

public static class WorkerSelections
{
    /// <summary>The Lead decides how many workers there are and which model each one uses.</summary>
    public const string Auto = "auto";

    /// <summary>The user picked every worker.</summary>
    public const string Manual = "manual";
}

/// <summary>
/// How many agents work in one step besides its Lead. A choice that does not count now (the workers of a single agent, the limit of a manual
/// team) is kept, so switching back brings it back.
/// </summary>
/// <param name="Mode">One of <see cref="TeamModes"/>.</param>
/// <param name="Selection">One of <see cref="WorkerSelections"/>.</param>
/// <param name="MaxWorkers">The most workers the Lead may use with <see cref="WorkerSelections.Auto"/>.</param>
/// <param name="Workers">The workers of <see cref="WorkerSelections.Manual"/>. Several may use the same model.</param>
public sealed record StepTeamDto(string Mode, string Selection, int MaxWorkers, IReadOnlyList<AgentChoiceDto> Workers)
{
    /// <summary>The most workers that can run in this step; 0 for a single agent.</summary>
    public int Limit() => Mode != TeamModes.MultiAgent ? 0 : Selection == WorkerSelections.Manual ? Workers.Count : MaxWorkers;
}

/// <summary>
/// D38: the agents of a ticket besides its Lead (the coding agent) and its reviewer. Implement and Code Review are independent.
/// </summary>
public sealed record TeamDto(StepTeamDto Implementation, StepTeamDto CodeReview);

/// <summary>One agent of a team run. Role: split | worker | reviewer | clarify. Status: running | succeeded | failed | cancelled | interrupted.</summary>
/// <param name="Position">1 for the first worker or reviewer.</param>
/// <param name="Title">The title of the agent's task.</param>
/// <param name="Summary">What the agent answered.</param>
/// <param name="Detail">Why the agent failed or stopped.</param>
public sealed record TeamAgentDto(string Id, string Role, int Position, string Label, AgentChoiceDto Agent, string Status,
    string? SessionId, string? Title, string? Summary, string? Detail, long StartedAt, long? EndedAt)
{
    /// <summary>1 for the first try. An agent that failed can be tried again in a new session.</summary>
    public int Attempt { get; init; } = 1;
}

/// <summary>The latest step run that used several agents. Phase: one of <see cref="TeamPhases"/>.</summary>
/// <param name="Agents">Every attempt of every agent: the split, then workers or reviewers by position and attempt.</param>
/// <param name="Conflicts">Files in which the work of two agents conflicted. The Lead resolves them.</param>
/// <param name="MaxWorkers">The limit that was configured when the run started.</param>
/// <param name="Note">Why the Lead works alone, or null.</param>
public sealed record TeamRunDto(string StepRunId, Column Step, string? Phase, IReadOnlyList<TeamAgentDto> Agents,
    IReadOnlyList<string> Conflicts, int MaxWorkers, string? Note);

/// <summary>The stage of a team run. A step run without a team has none.</summary>
public static class TeamPhases
{
    /// <summary>The Lead divides the work into tasks.</summary>
    public const string Split = "split";

    /// <summary>The workers do their tasks.</summary>
    public const string Workers = "workers";

    /// <summary>KanbanShift merges the results into the ticket's workspace.</summary>
    public const string Integrate = "integrate";

    /// <summary>The Lead resolves conflicts and completes the work.</summary>
    public const string Finish = "finish";

    /// <summary>Several reviewers read the same code without seeing each other's answers.</summary>
    public const string Review = "review";

    /// <summary>The Lead reviewer checks across files and combines the findings.</summary>
    public const string Combine = "combine";
}
