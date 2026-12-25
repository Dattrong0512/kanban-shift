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
            var usesKey = status.Profiles.Any(p => p.IsDefault && p.AuthMode == ProfileAuthMode.ApiKey);
            var reason = !status.Installed
                ? "Not installed."
                : usesKey || status.Auth.State is AuthState.LoggedIn or AuthState.Unknown ? null : "Sign in first.";
            agents.Add(new HelperAgentDto(status.Kind, status.DisplayName, reason is null, reason));
        }

        var gemini = launcher.CapabilitiesOf(ProviderKind.GeminiCli);
        var blocked = gemini.BlockedReason ?? (gemini.ApprovalRequests ? null : AgentCapabilities.NoHostApproval);
        agents.Add(new HelperAgentDto(ProviderKind.GeminiCli, "Gemini", blocked is null, blocked));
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
}
