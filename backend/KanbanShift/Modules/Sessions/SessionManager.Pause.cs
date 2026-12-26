using System.Text.Json;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Sessions;

/// <summary>D43: one agent writes in a workspace. The workflow hands it over only where nothing is half done.</summary>
internal sealed partial class SessionManager
{
    private static readonly TimeSpan PausePoll = TimeSpan.FromMilliseconds(100);

    public async Task<bool> PauseAsync(string sessionId, string heir, Action<string> waitingFor, CancellationToken ct = default)
    {
        string? told = null;
        try
        {
            while (true)
            {
                Live? stopping = null;
                using (var gateReference = _gates.Rent(sessionId))
                {
                    var gate = gateReference.Value;
                    await RequestTiming.WaitForLockAsync(gate, ct).ConfigureAwait(false);
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!_live.TryGetValue(sessionId, out var live) || live.Finished)
                        {
                            return await PauseQueuedAsync(sessionId, heir, ct).ConfigureAwait(false);
                        }

                        // Its turn just ended: the workflow takes the result.
                        if (live.StopStatus is not null || (live.Agent is not null && !live.TurnActive && !live.WaitingForLease))
                        {
                            return false;
                        }

                        live.Pausing = true;
                        if (StillWorking(live) is { } work)
                        {
                            if (work != told)
                            {
                                told = work;
                                waitingFor(work);
                            }
                        }
                        else
                        {
                            live.StopStatus = SessionStatus.Interrupted;
                            live.StopCode = SessionStopCodes.PausedForChat;
                            live.LeaseHeir = heir;
                            stopping = live;
                        }
                    }
                    finally
                    {
                        gate.Release();
                    }
                }

                if (stopping is not null)
                {
                    // From here on nothing can go back, so the caller must learn how it ended.
                    await DisposeAgentAsync(stopping).ConfigureAwait(false);
                    await stopping.Done.Task.ConfigureAwait(false);
                    return true;
                }

                await Task.Delay(PausePoll, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            await GoOnAsync(sessionId).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>A step that still waits in the queue has done nothing yet.</summary>
    private async Task<bool> PauseQueuedAsync(string sessionId, string heir, CancellationToken ct)
    {
        if (await ReadRowAsync(sessionId, ct).ConfigureAwait(false) is not { Status: "queued" } row)
        {
            return false;
        }

        await SetRowStatusAsync(row, "interrupted", SessionStopCodes.PausedForChat, null, ended: true, ct).ConfigureAwait(false);
        await leases.TransferAsync(row.Workspace_Path, sessionId, heir, row.Ticket_Id, CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    /// <summary>What has to end before the turn can stop, or null. A tool that waits for an approval has not started.</summary>
    private static string? StillWorking(Live live)
    {
        if (live.ActiveTools.Keys.FirstOrDefault(call => !live.AskedCalls.ContainsValue(call)) is { } running)
        {
            return live.ToolLabels.GetValueOrDefault(running) ?? "a tool";
        }

        return live.Agent?.IsWorkingBeside([.. live.AskedCalls.Values.OfType<string>()]) == true ? "a command in the background" : null;
    }

    private async Task GoOnAsync(string sessionId)
    {
        using var gateReference = _gates.Rent(sessionId);
        var gate = gateReference.Value;
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (!_live.TryGetValue(sessionId, out var live) || !live.Pausing)
            {
                return;
            }

            live.Pausing = false;
            var held = live.HeldApprovals.ToList();
            live.HeldApprovals.Clear();
            foreach (var request in held)
            {
                if (request.RequestId is { } id)
                {
                    live.AskedCalls.Remove(id);
                }

                await OnApprovalRequestedAsync(live, request).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The first line of a command, or the name of a tool, for "waiting for …".</summary>
    /// <param name="input">Already without secrets.</param>
    internal static string ToolLabel(string? tool, string? input)
    {
        if (input is not null)
        {
            try
            {
                using var json = JsonDocument.Parse(input);
                if (json.RootElement.ValueKind == JsonValueKind.Object
                    && json.RootElement.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String)
                {
                    var line = command.GetString()!.Trim().Split('\n', 2)[0].Trim();
                    return line.Length <= 80 ? line : line[..79] + "…";
                }
            }
            catch (JsonException)
            {
                // The name says enough.
            }
        }

        return tool ?? "a tool";
    }

    /// <summary>D41: what the files looked like before an agent changes them. A turn never waits for a user because this failed.</summary>
    private async Task SaveCheckpointAsync(Live live)
    {
        if (checkpoints is null || live.Mode != AgentMode.Write || live.InTeam || live.TicketId is not { } ticketId)
        {
            return;
        }

        try
        {
            await checkpoints.SaveAsync(ticketId, live.Workspace, CheckpointReason.Turn, null, live.Life.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogWarning("Session {Session}: no checkpoint before this turn: {Reason}", live.Id, ex.Message);
        }
    }
}
