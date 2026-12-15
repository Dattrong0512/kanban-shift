using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Providers.Agents;

internal sealed class AgentLauncher(ProcessLauncher launcher, ProviderService providers, SecretRedactor redactor, AppPaths paths, ILoggerFactory logs)
    : IAgentLauncher
{
    public AgentCapabilities CapabilitiesOf(ProviderKind kind) => kind == ProviderKind.ClaudeCode ? ClaudeCodeAgent.Caps : CodexAgent.Caps;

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
            redactor.Register(spec.McpToken);
        }

        var home = spec.Profile.CodexHome ?? providers.EnsureCodexHome();
        return await CodexAgent.StartAsync(launcher, spec, home, logs.CreateLogger<CodexAgent>(), ct).ConfigureAwait(false);
    }
}
