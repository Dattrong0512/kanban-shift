using System.Text.Json;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow.Team;

/// <summary>What a team run must still know after a restart (<c>step_runs.team_state_json</c>).</summary>
internal sealed record TeamRunState
{
    /// <summary>The run whose id is in the names of the worktrees and Git refs: this run, or an earlier one whose work a retry took over.</summary>
    public string? GitRunId { get; init; }

    /// <summary>The fingerprint of the workspace when the snapshot was made (D6). Finished work only fits while the workspace still has it.</summary>
    public string? SnapshotTree { get; init; }

    /// <summary>The ticket's team when the run started. Finished work is only reused while the same agents are picked.</summary>
    public TeamDto? Team { get; init; }

    /// <summary>Files in which the results of two workers, or a worker and the user, conflicted.</summary>
    public IReadOnlyList<string> Conflicts { get; init; } = [];

    /// <summary>Files that a worker changed outside the paths of its task.</summary>
    public IReadOnlyList<string> Outside { get; init; } = [];

    /// <summary>Why a task is left to the Lead, by the position of the task.</summary>
    public IReadOnlyDictionary<int, string> Open { get; init; } = new Dictionary<int, string>();

    /// <summary>Why the Lead works alone, in words for the user. Null when the team works as configured.</summary>
    public string? Note { get; init; }

    /// <summary>The stored state, or an empty one when there is none or it cannot be read.</summary>
    public static TeamRunState Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new TeamRunState();
        }

        try
        {
            var state = JsonSerializer.Deserialize<TeamRunState>(json, EventEnvelope.Json) ?? new TeamRunState();
            return state with
            {
                Conflicts = state.Conflicts ?? [],
                Outside = state.Outside ?? [],
                Open = state.Open ?? new Dictionary<int, string>(),
            };
        }
        catch (JsonException)
        {
            return new TeamRunState();
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, EventEnvelope.Json);
}
