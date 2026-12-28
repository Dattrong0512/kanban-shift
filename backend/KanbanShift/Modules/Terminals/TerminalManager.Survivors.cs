using System.Text.Json;
using KanbanShift.Infrastructure.Terminals;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Terminals.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Terminals;

/// <summary>D41: terminals that went on in the daemon while the app was closed.</summary>
internal sealed partial class TerminalManager
{
    /// <summary>What the next run of the app needs to go on with a terminal. The daemon keeps it in memory.</summary>
    private sealed record TerminalMeta(string? McpToken, string? Step, string? McpConfigPath);

    private static string? MetaOf(LiveTerminal live) =>
        live.McpToken is null ? null : JsonSerializer.Serialize(new TerminalMeta(live.McpToken, StepOf(live), live.McpConfigPath));

    private static string StepOf(LiveTerminal live) => live.Role == TerminalRole.Review ? "terminal_review" : "terminal";

    private static string WireOf(ProviderKind provider) => provider == ProviderKind.Codex ? "codex" : "claudeCode";

    private async Task AdoptSurvivorsAsync(CancellationToken ct)
    {
        IReadOnlyList<DaemonSession> running;
        try
        {
            running = await daemon.ListAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TerminalDaemonException or TimeoutException)
        {
            log.LogWarning("Could not ask the terminal service for running terminals: {Reason}", ex.Message);
            running = [];
        }

        foreach (var session in running)
        {
            // Chats take their programs back themselves.
            if (await store.GetAsync(session.SessionId, ct).ConfigureAwait(false) is not { } row || row.Kind == TerminalKind.Chat)
            {
                continue;
            }

            try
            {
                await AdoptAsync(session, row, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TerminalDaemonException or TimeoutException or IOException)
            {
                log.LogWarning("Terminal {Terminal} runs, but the app could not connect to it: {Reason}", session.SessionId, ex.Message);
                _terminals.TryRemove(session.SessionId, out _);
            }
        }

        await ReattachChatsAsync(running, ct).ConfigureAwait(false);
    }

    private async Task AdoptAsync(DaemonSession session, TerminalSessionRecord row, CancellationToken ct)
    {
        var issueKey = row.TicketId is null ? null : (await tickets.GetAsync(row.TicketId, ct).ConfigureAwait(false))?.IssueKey ?? row.TicketId;
        var live = LiveTerminal.FromPersisted(row, issueKey, options.ScrollbackCapacityBytes, running: true);
        live.Status = TerminalStatus.Running;
        live.Cols = session.Cols;
        live.Rows = session.Rows;
        RestoreGrant(live, session.Meta);
        live.OutputFlushTask = Task.Run(() => FlushOutputLoopAsync(live), CancellationToken.None);
        lock (_stateLock)
        {
            _terminals[live.Id] = live;
            TrackActiveLocked(live.TicketId, live.Id);
        }

        await HoldWorkspaceAsync(live, ct).ConfigureAwait(false);
        var process = await daemon.AdoptAsync(
            live.Id,
            bytes => OnProcessOutput(live, bytes),
            exitCode => _ = Task.Run(() => FinishTerminalAsync(live, exitCode, errorDetail: null)),
            ct).ConfigureAwait(false);
        lock (_stateLock)
        {
            live.Process = process;
        }

        if (process is null)
        {
            await FinishTerminalAsync(live, exitCode: null, errorDetail: null).ConfigureAwait(false);
            return;
        }

        if (live.Kind == TerminalKind.Agent && live.Provider == ProviderKind.Codex && string.IsNullOrWhiteSpace(live.CliSessionId))
        {
            StartCodexSessionWatcher(live);
        }

        log.LogInformation("Terminal {Terminal} went on while the app was closed.", live.Id);
    }

    private void RestoreGrant(LiveTerminal live, string? stored)
    {
        TerminalMeta? meta = null;
        try
        {
            meta = stored is null ? null : JsonSerializer.Deserialize<TerminalMeta>(stored);
        }
        catch (JsonException)
        {
            // Written by another version. The terminal works, only without the ticket tools.
        }

        if (meta?.McpToken is not { } token)
        {
            return;
        }

        mcp.Restore(token, live.Id, live.ProjectId, live.TicketId, meta.Step, WireOf(live.Provider));
        live.McpToken = token;
        live.McpConfigPath = meta.McpConfigPath;
        live.HasMcpGrant = true;
    }

    /// <summary>The CLI is running and may write, so nobody else may. Limits do not apply: it started within them.</summary>
    private async Task HoldWorkspaceAsync(LiveTerminal live, CancellationToken ct)
    {
        if (live.Kind != TerminalKind.Agent)
        {
            return;
        }

        if (!live.IsReadOnly)
        {
            var holder = await leases.TryAcquireAsync(live.WorkspacePath, "session", WorkspaceLeaseHolders.ForTerminal(live.Id), live.TicketId, ct).ConfigureAwait(false);
            live.HoldsWorkspaceLease = holder is null;
            if (holder is not null)
            {
                log.LogWarning("Terminal {Terminal} runs, but {Holder} holds its workspace.", live.Id, holder.HolderKind);
            }
        }

        live.HoldsSlot = (await slots.TryAcquireAsync(live.Id, AgentSlotSource.Terminal, live.Provider, live.IsSubscription, ct).ConfigureAwait(false)).Acquired;
    }
}
