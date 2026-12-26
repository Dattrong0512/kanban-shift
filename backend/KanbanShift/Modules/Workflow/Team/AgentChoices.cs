using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow.Team;

/// <summary>D38: whether an agent can work now: installed, signed in, below its usage limit, with a model and effort that its CLI offers.</summary>
internal sealed class AgentChoices(IProviderRegistry providers, IHelperAgents helpers, IAgentLauncher launcher, TimeProvider time)
{
    /// <summary>What a Lead may give to its workers.</summary>
    public sealed record Offer(ProviderKind Provider, string Name, IReadOnlyList<ModelDto> Models);

    /// <summary>
    /// Why this choice cannot be used now, in words for the user; null when it can. Several workers often share a provider, so callers that check a
    /// list pass the providers they already read.
    /// </summary>
    public async Task<string?> ProblemAsync(AgentChoiceDto choice, bool write, IReadOnlyList<ProviderStatusDto>? known = null, CancellationToken ct = default)
    {
        try
        {
            _ = TeamSettings.Agent(choice, "This agent", write, launcher.CapabilitiesOf);
        }
        catch (WorkflowException ex)
        {
            return ex.Message;
        }

        if (await helpers.ProblemAsync(choice.Provider, choice.ProfileId, ct).ConfigureAwait(false) is { } problem)
        {
            return problem;
        }

        var status = (known ?? await providers.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(p => p.Kind == choice.Provider);
        if (status is not null && Limited(status, choice.ProfileId))
        {
            return $"The {status.DisplayName} usage limit is reached.";
        }

        return ModelProblem(status is null
            ? await providers.ModelsAsync(choice.Provider, ct).ConfigureAwait(false)
            : new AgentModelsDto(status.Kind, status.DisplayName, status.Models), choice);
    }

    /// <summary>The model and the effort against what the CLI lists. A CLI that lists nothing decides by itself when it starts.</summary>
    internal static string? ModelProblem(AgentModelsDto agent, AgentChoiceDto choice)
    {
        if (agent.Models.Count == 0)
        {
            return null;
        }

        var model = choice.Model is null ? agent.Models.FirstOrDefault(m => m.IsDefault) : Find(agent.Models, choice.Model);
        if (choice.Model is not null && model is null)
        {
            return $"{agent.Name} does not offer the model {choice.Model}.";
        }

        return choice.Effort is { } effort && model?.Efforts is { Count: > 0 } efforts && !efforts.Contains(effort, StringComparer.OrdinalIgnoreCase)
            ? $"{model.DisplayName} does not support the reasoning effort {effort}."
            : null;
    }

    /// <summary>The providers a Lead can choose from right now.</summary>
    public async Task<IReadOnlyList<Offer>> OffersAsync(bool write, CancellationToken ct = default)
    {
        var offers = new List<Offer>();
        var known = await providers.ListAsync(ct).ConfigureAwait(false);
        foreach (var kind in Enum.GetValues<ProviderKind>())
        {
            var can = launcher.CapabilitiesOf(kind);
            var status = known.FirstOrDefault(p => p.Kind == kind);
            if (can.BlockedReason is null && can.SupportsStructuredOutput && (write ? can.ApprovalRequests : can.ReadOnly)
                && (status is null || !Limited(status, null)) && await helpers.ProblemAsync(kind, null, ct).ConfigureAwait(false) is null)
            {
                var agent = await providers.ModelsAsync(kind, ct).ConfigureAwait(false);
                offers.Add(new Offer(kind, agent.Name, [.. agent.Models.Where(m => !m.Older)]));
            }
        }

        return offers;
    }

    private bool Limited(ProviderStatusDto status, string? profileId)
    {
        var profile = status.Profiles.FirstOrDefault(p => profileId is null ? p.IsDefault : p.Id == profileId);
        return profile?.AuthMode == ProfileAuthMode.Subscription
            && status.Quota is { Limited: true, ResetsAt: { } reset } && reset > time.GetUtcNow().ToUnixTimeMilliseconds();
    }

    private static ModelDto? Find(IReadOnlyList<ModelDto> models, string id) =>
        models.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase) || string.Equals(m.ResolvedId, id, StringComparison.OrdinalIgnoreCase))
        ?? models.FirstOrDefault(m => string.Equals(Family(m.Id), Family(id), StringComparison.OrdinalIgnoreCase)
            || string.Equals(Family(m.ResolvedId), Family(id), StringComparison.OrdinalIgnoreCase));

    /// <summary>Claude names the same model with a larger context "opus[1m]".</summary>
    private static string? Family(string? id) => id?.Split('[')[0];
}
