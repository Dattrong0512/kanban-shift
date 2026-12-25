using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions;

internal sealed class HelperAgents(IProviderRegistry providers, IAgentLauncher launcher) : IHelperAgents
{
    public async Task<IReadOnlyList<HelperAgentDto>> ListAsync(CancellationToken ct = default)
    {
        var agents = new List<HelperAgentDto>();
        foreach (var status in await providers.ListAsync(ct).ConfigureAwait(false))
        {
            var reason = Reason(status, status.Profiles.FirstOrDefault(p => p.IsDefault));
            agents.Add(new HelperAgentDto(status.Kind, status.DisplayName, reason is null, reason));
        }

        var blocked = GeminiReason();
        agents.Add(new HelperAgentDto(ProviderKind.GeminiCli, GeminiName, blocked is null, blocked));
        return agents;
    }

    public async Task<ProviderKind> ChooseAsync(IEnumerable<ProviderKind?> preferred, CancellationToken ct = default)
    {
        var available = (await ListAsync(ct).ConfigureAwait(false)).Where(a => a.Available).Select(a => a.Kind).ToList();
        foreach (var kind in preferred)
        {
            if (kind is { } wanted && available.Contains(wanted))
            {
                return wanted;
            }
        }

        return available.Count > 0
            ? available[0]
            : throw new AgentQuestionException("no_agent", "No agent is ready. Sign in to one in Settings → Providers.");
    }

    public async Task<string?> ProblemAsync(ProviderKind provider, string? profileId, CancellationToken ct = default)
    {
        if (provider == ProviderKind.GeminiCli)
        {
            return GeminiReason() is { } blocked ? $"{GeminiName} cannot run now. {blocked}" : null;
        }

        var status = (await providers.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(p => p.Kind == provider);
        if (status is null)
        {
            return "This agent is not available on this computer.";
        }

        var profile = status.Profiles.FirstOrDefault(p => profileId is null ? p.IsDefault : p.Id == profileId);
        if (profileId is not null && profile is null)
        {
            return $"The chosen {status.DisplayName} profile no longer exists. Choose another one.";
        }

        return Reason(status, profile) is { } reason ? $"{status.DisplayName} cannot run now. {reason}" : null;
    }

    private const string GeminiName = "Gemini";

    private string? GeminiReason()
    {
        var gemini = launcher.CapabilitiesOf(ProviderKind.GeminiCli);
        return gemini.BlockedReason ?? (gemini.ApprovalRequests ? null : AgentCapabilities.NoHostApproval);
    }

    private static string? Reason(ProviderStatusDto status, ProfileDto? profile)
    {
        if (!status.Installed)
        {
            return "Not installed.";
        }

        return profile?.AuthMode == ProfileAuthMode.ApiKey || status.Auth.State is AuthState.LoggedIn or AuthState.Unknown ? null : "Sign in first.";
    }
}
