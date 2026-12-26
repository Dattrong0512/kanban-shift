using System.Text.Json;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow.Team;

/// <summary>D38: checks, reads and writes the agents that the user picked for a ticket or as the default of a project.</summary>
internal static class TeamSettings
{
    public const int MaxWorkers = 10;
    public const int DefaultWorkers = 2;
    private const int MaxProfileIdLength = 100;

    public static readonly StepTeamDto SingleAgent = new(TeamModes.SingleAgent, WorkerSelections.Auto, DefaultWorkers, []);

    /// <summary>A single agent and one reviewer.</summary>
    public static readonly TeamDto Default = new(SingleAgent, SingleAgent);

    /// <summary>The team as it is stored. Throws <c>invalid_team</c> with the reason in words for the user.</summary>
    public static TeamDto Validate(TeamDto? team, Func<ProviderKind, AgentCapabilities> capabilitiesOf) =>
        team is null
            ? Default
            : new TeamDto(Step(team.Implementation, "Implementation", write: true, capabilitiesOf), Step(team.CodeReview, "Code Review", write: false, capabilitiesOf));

    /// <summary>The stored team, or the default one. A value that cannot be read counts as none: the ticket then works with single agents.</summary>
    public static TeamDto Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Default;
        }

        try
        {
            var team = JsonSerializer.Deserialize<TeamDto>(json, EventEnvelope.Json);
            return new TeamDto(Read(team?.Implementation), Read(team?.CodeReview));
        }
        catch (JsonException)
        {
            return Default;
        }
    }

    public static string ToJson(TeamDto team) => JsonSerializer.Serialize(team, EventEnvelope.Json);

    /// <summary>
    /// The choice with trimmed values. Throws <c>invalid_team</c> when this provider can never do the work; whether it is signed in now is a
    /// different question (<see cref="AgentChoices"/>).
    /// </summary>
    public static AgentChoiceDto Agent(AgentChoiceDto? choice, string who, bool write, Func<ProviderKind, AgentCapabilities> capabilitiesOf)
    {
        if (choice is null || !Enum.IsDefined(choice.Provider))
        {
            throw Invalid($"{who} needs a provider.");
        }

        var can = capabilitiesOf(choice.Provider);
        if (can.BlockedReason is { } blocked)
        {
            throw Invalid($"{who} cannot use this provider. {blocked}");
        }

        if (!can.SupportsStructuredOutput || (write ? !can.ApprovalRequests : !can.ReadOnly))
        {
            throw Invalid($"{who} cannot use this provider: its CLI does not support this role.");
        }

        var profile = string.IsNullOrWhiteSpace(choice.ProfileId) ? null : choice.ProfileId.Trim();
        if (profile is { Length: > MaxProfileIdLength })
        {
            throw Invalid($"{who} has an invalid provider profile.");
        }

        return new AgentChoiceDto(
            choice.Provider,
            profile,
            string.IsNullOrWhiteSpace(choice.Model)
                ? null
                : WorkflowEngine.AgentModel(choice.Model) ?? throw Invalid($"{who} has an invalid model."),
            string.IsNullOrWhiteSpace(choice.Effort)
                ? null
                : WorkflowEngine.AgentEffort(choice.Effort) ?? throw Invalid($"{who} has an invalid reasoning effort."));
    }

    private static StepTeamDto Step(StepTeamDto? step, string name, bool write, Func<ProviderKind, AgentCapabilities> capabilitiesOf)
    {
        // A client may leave a part out of its JSON.
        if (step is null)
        {
            return SingleAgent;
        }

        if (step.Mode is not (TeamModes.SingleAgent or TeamModes.MultiAgent))
        {
            throw Invalid($"{name}: choose a single agent or a team.");
        }

        if (step.Selection is not (WorkerSelections.Auto or WorkerSelections.Manual))
        {
            throw Invalid($"{name}: choose automatic or manual workers.");
        }

        if (step.MaxWorkers is < 1 or > MaxWorkers || step.Workers is { Count: > MaxWorkers })
        {
            throw Invalid($"{name}: a team has 1 to {MaxWorkers} workers besides its Lead.");
        }

        IReadOnlyList<AgentChoiceDto> workers = step.Workers ?? [];
        if (step is { Mode: TeamModes.MultiAgent, Selection: WorkerSelections.Manual } && workers.Count == 0)
        {
            throw Invalid($"{name}: add a worker, or let the Lead choose the workers.");
        }

        return new StepTeamDto(step.Mode, step.Selection, step.MaxWorkers,
            [.. workers.Select((w, i) => Agent(w, $"{name} worker {i + 1}", write, capabilitiesOf))]);
    }

    private static StepTeamDto Read(StepTeamDto? step) =>
        step is { Mode: TeamModes.SingleAgent or TeamModes.MultiAgent, Selection: WorkerSelections.Auto or WorkerSelections.Manual }
            ? step with
            {
                MaxWorkers = Math.Clamp(step.MaxWorkers, 1, MaxWorkers),
                Workers = step.Workers ?? [],
            }
            : SingleAgent;

    private static WorkflowException Invalid(string message) => new("invalid_team", message);
}
