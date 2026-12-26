using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.Providers.Agents.Terminal;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Terminals.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Providers.Agents;

internal sealed class AgentLauncher(ProcessLauncher launcher, ProviderService providers, AdditionalCli additional, SecretRedactor redactor, AppPaths paths,
    AgentHooks hooks, Func<ITerminalPrograms> terminals, TimeProvider time, ILoggerFactory logs) : IAgentLauncher
{
    /// <summary>Settings of the CLIs in terminals. They last as long as the CLI, so nothing here is removed by age.</summary>
    private string ChatFolder => Path.Combine(paths.Runtime, "chats");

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

        if (await RunsInTerminalAsync(spec, ct).ConfigureAwait(false))
        {
            return spec.Profile.Kind == ProviderKind.ClaudeCode
                ? await ClaudeTerminalAgent.StartAsync(terminals(), hooks, spec, redactor, ChatFolder, time, logs.CreateLogger<ClaudeTerminalAgent>(), ct)
                    .ConfigureAwait(false)
                : await CodexTerminalAgent.StartAsync(terminals(), spec, CodexHomeOf(spec), redactor, logs.CreateLogger<CodexTerminalAgent>(), ct)
                    .ConfigureAwait(false);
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

        return await CodexAgent.StartAsync(launcher, spec, CodexHomeOf(spec), logs.CreateLogger<CodexAgent>(), ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> ListRunningAsync(CancellationToken ct = default)
    {
        IReadOnlyList<string> running;
        try
        {
            running = await terminals().ListAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TerminalException or TimeoutException)
        {
            logs.CreateLogger<AgentLauncher>().LogWarning("Could not ask the terminal service for running chats: {Reason}", ex.Message);
            return [];
        }

        if (Directory.Exists(ChatFolder))
        {
            foreach (var file in Directory.EnumerateFiles(ChatFolder).Where(f => !running.Contains(Path.GetFileName(f).Split('.')[0])))
            {
                PrivateFile.Delete(file);
            }
        }

        return [.. running.Select(id => id.Split('.')[0]).Distinct(StringComparer.Ordinal)];
    }

    public async Task<IAgentSession?> ReattachAsync(AgentSessionSpec spec, Action<string> restoreToken, CancellationToken ct = default) => spec.Profile.Kind switch
    {
        ProviderKind.ClaudeCode => await ClaudeTerminalAgent.ReattachAsync(terminals(), hooks, spec, ChatFolder, restoreToken, time,
            logs.CreateLogger<ClaudeTerminalAgent>(), ct).ConfigureAwait(false),
        ProviderKind.Codex => await CodexTerminalAgent.ReattachAsync(terminals(), spec, CodexHomeOf(spec), redactor, restoreToken,
            logs.CreateLogger<CodexTerminalAgent>(), ct).ConfigureAwait(false),
        _ => null,
    };

    private async Task<bool> RunsInTerminalAsync(AgentSessionSpec spec, CancellationToken ct)
    {
        if (spec is not { Chat: not null, OutputJsonSchema: null, Profile.Kind: ProviderKind.ClaudeCode or ProviderKind.Codex } || !terminals().Available)
        {
            return false;
        }

        var status = (await providers.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(s => s.Kind == spec.Profile.Kind);
        return Version.TryParse(status?.Version, out var version)
            && version >= (spec.Profile.Kind == ProviderKind.ClaudeCode ? ClaudeTerminalAgent.MinimumVersion : CodexTerminalAgent.MinimumVersion);
    }

    private string CodexHomeOf(AgentSessionSpec spec) => spec.Profile.CodexHome ?? providers.EnsureCodexHome();
}
