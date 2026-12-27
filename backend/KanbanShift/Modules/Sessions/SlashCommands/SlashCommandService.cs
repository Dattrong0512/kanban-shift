using KanbanShift.Modules.Automation.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions.SlashCommands;

/// <summary>
/// Builds the slash command list for a provider in a project (and optional ticket workspace),
/// combining live observed commands, static built-ins, and safe project/user custom commands and skills.
/// </summary>
internal sealed class SlashCommandService(
    IProjectsFacade projects,
    IEnumerable<ITicketWorkspaceLookup> workspaceLookups,
    ObservedSlashCommands observed,
    SlashCommandOptions options,
    IAutomation automation)
{
    public async Task<IReadOnlyList<SlashCommandDto>> ListAsync(
        string projectId,
        ProviderKind provider,
        string? ticketId,
        CancellationToken ct = default)
    {
        var project = await projects.GetAsync(projectId, ct).ConfigureAwait(false)
            ?? throw new SessionException("not_found", "Project not found.");

        var workspaceRoot = await ResolveWorkspaceRootAsync(project.RepoPath, ticketId, ct).ConfigureAwait(false);
        var userHomeRoot = ResolveUserHomeRoot();

        var builtIns = BuiltInsFor(provider);
        var custom = SlashCommandFileScanner.Scan(provider, workspaceRoot, userHomeRoot);
        var liveObserved = observed.Get(provider, projectId);

        var skills = await automation.SkillCatalogAsync(projectId, "*", ProviderWireNames.ToWireName(provider), ct).ConfigureAwait(false);
        return [.. skills.Select(skill => new SlashCommandDto($"skill:{skill.Name}", skill.Description, null,
            SlashCommandSources.Skill, SlashCommandActions.ApplySkill)), .. Merge(builtIns, custom, liveObserved)];
    }

    internal static IReadOnlyList<SlashCommandDto> BuiltInsFor(ProviderKind provider) => provider switch
    {
        ProviderKind.ClaudeCode => ClaudeBuiltInCommands.All,
        ProviderKind.Codex => CodexBuiltInCommands.All,
        ProviderKind.GeminiCli => GeminiBuiltInCommands.All,
        _ => [],
    };

    internal static IReadOnlyList<SlashCommandDto> Merge(
        IReadOnlyList<SlashCommandDto> builtIns,
        IReadOnlyList<SlashCommandDto> custom,
        IReadOnlyList<AgentSlashCommand>? liveObserved)
    {
        var byName = new Dictionary<string, SlashCommandDto>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        void Put(SlashCommandDto item)
        {
            if (byName.TryAdd(item.Name, item))
            {
                order.Add(item.Name);
            }
        }

        // 1. Built-ins first (app mappings always win over custom/observed actions).
        foreach (var item in builtIns)
        {
            Put(item);
        }

        // 2. Custom project/user commands and skills (project scanned before user so project wins on name clashes).
        foreach (var item in custom)
        {
            Put(item);
        }

        // 3. Prefer the live CLI-reported list over the static send/terminal assumptions when available.
        if (liveObserved is not null)
        {
            var observedMap = new Dictionary<string, AgentSlashCommand>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in liveObserved)
            {
                var normalized = item.Name.Trim().TrimStart('/');
                if (!string.IsNullOrWhiteSpace(normalized) && !observedMap.ContainsKey(normalized))
                {
                    observedMap[normalized] = item with
                    {
                        Name = normalized,
                    };
                }
            }

            // Downgrade static built-in "send" commands that the live CLI did not report.
            foreach (var key in order.ToArray())
            {
                var existing = byName[key];
                if (existing.Source == SlashCommandSources.BuiltIn
                    && existing.Action == SlashCommandActions.Send
                    && !observedMap.ContainsKey(existing.Name))
                {
                    byName[key] = existing with
                    {
                        Action = SlashCommandActions.Terminal,
                    };
                }
            }

            // Upgrade or add live CLI-reported commands as "send" (unless mapped to a KanbanShift app action).
            foreach (var live in observedMap.Values)
            {
                if (byName.TryGetValue(live.Name, out var existing))
                {
                    var description = !string.IsNullOrWhiteSpace(live.Description) ? live.Description : existing.Description;
                    var hint = !string.IsNullOrWhiteSpace(live.ArgumentHint) ? live.ArgumentHint : existing.ArgumentHint;
                    var action = existing.Action == SlashCommandActions.App ? SlashCommandActions.App : SlashCommandActions.Send;
                    byName[existing.Name] = existing with
                    {
                        Description = description,
                        ArgumentHint = hint,
                        Action = action,
                    };
                }
                else
                {
                    Put(new SlashCommandDto(
                        live.Name,
                        string.IsNullOrWhiteSpace(live.Description) ? $"Run /{live.Name}." : live.Description,
                        live.ArgumentHint,
                        SlashCommandSources.BuiltIn,
                        SlashCommandActions.Send));
                }
            }
        }

        return [.. order.Select(key => byName[key])];
    }

    private async Task<string> ResolveWorkspaceRootAsync(string projectRepoPath, string? ticketId, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(ticketId))
        {
            foreach (var lookup in workspaceLookups)
            {
                var resolved = await lookup.FindWorkspacePathAsync(ticketId, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(resolved) && Directory.Exists(resolved))
                {
                    return resolved;
                }
            }
        }

        return projectRepoPath;
    }

    private string? ResolveUserHomeRoot()
    {
        if (options.UserHomeDirectory is not null)
        {
            return string.IsNullOrWhiteSpace(options.UserHomeDirectory) ? null : options.UserHomeDirectory;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(home) ? null : home;
    }
}
