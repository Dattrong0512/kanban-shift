using System.Collections.Concurrent;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Sessions.SlashCommands;

/// <summary>
/// Stores the latest live slash command list reported by structured CLI sessions
/// (Claude <c>system/init</c> <c>slash_commands</c> and ACP <c>available_commands_update</c>)
/// per provider and project.
/// </summary>
internal sealed class ObservedSlashCommands
{
    private readonly ConcurrentDictionary<(ProviderKind Provider, string ProjectId), IReadOnlyList<AgentSlashCommand>> _byProject = new();

    public void Record(ProviderKind provider, string projectId, IReadOnlyList<AgentSlashCommand> commands)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return;
        }

        _byProject[(provider, projectId)] = [.. commands];
    }

    public IReadOnlyList<AgentSlashCommand>? Get(ProviderKind provider, string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return null;
        }

        return _byProject.TryGetValue((provider, projectId), out var list) ? list : null;
    }
}
