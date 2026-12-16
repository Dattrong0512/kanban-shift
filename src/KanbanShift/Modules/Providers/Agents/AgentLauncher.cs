using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Providers.Agents;

internal sealed class AgentLauncher(ProcessLauncher launcher, ProviderService providers, AdditionalCli additional, SecretRedactor redactor, AppPaths paths, ILoggerFactory logs)
    : IAgentLauncher
{
    public AgentCapabilities CapabilitiesOf(ProviderKind kind) => kind switch
    {
        ProviderKind.ClaudeCode => ClaudeCodeAgent.Caps,
        ProviderKind.Codex => CodexAgent.Caps,
        _ => additional.CapabilitiesOf(kind),
    };

    public async Task<IAgentSession> StartAsync(AgentSessionSpec spec, CancellationToken ct = default)
    {
        if (!Directory.Exists(spec.WorkspacePath))
        {
            throw new AgentStartException("workspace_missing", "The workspace folder does not exist: " + spec.WorkspacePath);
        }

        if (spec.Profile.Kind == ProviderKind.ClaudeCode)
        {
            return await ClaudeCodeAgent.StartAsync(launcher, spec, redactor, Path.Combine(paths.Runtime, "mcp"), logs.CreateLogger<ClaudeCodeAgent>(), ct).ConfigureAwait(false);
        }

        if (spec.McpToken is not null)
        {
            redactor.RegisterScope("mcp:" + spec.SessionId, spec.McpToken);
        }

        if (spec.Profile.Kind != ProviderKind.Codex)
        {
            return await additional.StartAsync(spec, paths, ct).ConfigureAwait(false);
        }

        var home = spec.Profile.CodexHome ?? providers.EnsureCodexHome();
        return await CodexAgent.StartAsync(launcher, spec, home, logs.CreateLogger<CodexAgent>(), ct).ConfigureAwait(false);
    }
}
