using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Sessions;

/// <summary>D42: chats whose CLI runs in a terminal. It goes on without the app, and the user can type into it.</summary>
internal sealed partial class SessionManager
{
    public async Task ReattachAsync(CancellationToken ct = default)
    {
        var running = await launcher.ListRunningAsync(ct).ConfigureAwait(false);
        List<SessionRow> rows;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            rows = [.. await c.QueryAsync<SessionRow>(new CommandDefinition(
                $"SELECT {SessionColumns} FROM agent_sessions WHERE status IN @active AND id IN @running", new
                {
                    active = ActiveStatuses,
                    running,
                }, cancellationToken: ct)).ConfigureAwait(false)];
        }

        var statuses = rows.Count == 0 ? [] : await providers.ListAsync(ct).ConfigureAwait(false);
        foreach (var row in rows.Where(r => !_live.ContainsKey(r.Id)))
        {
            try
            {
                if (await ReattachAsync(row, IsSubscription(statuses, KindOf(row.Provider_Kind), row.Profile_Id), ct).ConfigureAwait(false))
                {
                    continue;
                }
            }
            catch (Exception ex) when (ex is ProviderException or AgentStartException or IOException or TimeoutException)
            {
                log.LogWarning("Session {Session} runs, but the app could not connect to it: {Reason}", row.Id, ex.Message);
            }

            await SetRowStatusAsync(row, "interrupted", "app_restarted", "The agent ended while KanbanShift was closed. Click Retry to continue.", ended: true, ct)
                .ConfigureAwait(false);
        }
    }

    private async Task<bool> ReattachAsync(SessionRow row, bool subscription, CancellationToken ct)
    {
        var live = NewLive(row, subscription, holdsLease: false);
        var profile = await providers.ResolveAsync(live.Kind, row.Profile_Id, ct).ConfigureAwait(false);
        var spec = new AgentSessionSpec(live.Id, row.Workspace_Path, live.Mode, profile, row.Model ?? profile.Model, row.System_Prompt, null, null, null,
            row.Cli_Session_Id, live.ApprovalMode, row.Effort)
        {
            DisabledBuiltInRules = await permissionRules.GetDisabledBuiltInRulesAsync(live.ProjectId, ct).ConfigureAwait(false),
            Chat = new ChatPlace(row.Project_Id, row.Ticket_Id),
        };

        // Text that was cut off comes again from the CLI, as a whole.
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "DELETE FROM session_messages WHERE session_id = @id AND status = 'partial'", new
            {
                id = live.Id,
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
        using var gateReference = _gates.Rent(live.Id);
        var gate = gateReference.Value;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var agent = await launcher.ReattachAsync(spec, token => mcp.Restore(token, live.Id, live.ProjectId, live.TicketId, null, row.Provider_Kind), ct)
                .ConfigureAwait(false);
            if (agent is null)
            {
                return false;
            }

            live.Agent = agent;
            live.TurnActive = agent.TurnActive;
            _live[live.Id] = live;
            if (live.TurnActive)
            {
                live.ResetTurnTelemetry(Now());
                live.HoldsWorkspaceLease = live.Mode == AgentMode.Write
                    && await leases.TryAcquireAsync(live.Workspace, "session", live.Id, live.TicketId, ct).ConfigureAwait(false) is null;
            }

            // Limits do not apply: it started within them.
            await slots.TryAcquireAsync(live.Id, AgentSlotSource.Session, live.Kind, subscription, ct).ConfigureAwait(false);
            await SetLiveStatusAsync(live, live.TurnActive ? SessionStatus.Running : SessionStatus.Idle, null, null, ct).ConfigureAwait(false);
            _ = Task.Run(() => PumpEventsAsync(live, agent), CancellationToken.None);
            _ = Task.Run(() => FlushLoopAsync(live), CancellationToken.None);
            await DispatchNextAsync(live, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        log.LogInformation("Session {Session} went on while the app was closed.", live.Id);
        return true;
    }

    /// <summary>The app stops. The record stays as it is, so the next run finds an active session.</summary>
    private async Task LeaveAsync(Live live)
    {
        using var gateReference = _gates.Rent(live.Id);
        var gate = gateReference.Value;
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            live.Finished = true;
            live.IdleTimer?.Dispose();
            await live.Life.CancelAsync().ConfigureAwait(false);
            await FlushPartialAsync(live, complete: false, default).ConfigureAwait(false);
            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("UPDATE agent_sessions SET last_seq = MAX(last_seq, @seq) WHERE id = @id", new
            {
                id = live.Id,
                seq = live.Seq,
            }, tx))).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
            live.Done.TrySetResult();
        }
    }

    /// <summary>The user answered in the terminal, and the CLI does not say how.</summary>
    private async Task OnApprovalAnsweredAsync(Live live, string requestId)
    {
        var updated = await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            UPDATE approval_requests SET status = 'expired', decided_by = 'user', resolved_at = @now
            WHERE session_id = @id AND request_id = @requestId AND status = 'pending'
            """, new
            {
                id = live.Id,
                requestId,
                now = Now(),
            }, tx))).ConfigureAwait(false);
        if (updated == 0)
        {
            return;
        }

        live.AskedCalls.Remove(requestId);
        if (live.PendingApproval?.RequestId == requestId)
        {
            live.PendingApproval = null;
        }

        await EmitAsync(live, "approvalResolved", new
        {
            requestId,
            decision = "expired",
            scope = (string?)null,
            decidedBy = "user",
        }, persist: true, default).ConfigureAwait(false);
        if (live.PendingApproval is null)
        {
            await SetLiveStatusAsync(live, live.TurnActive ? SessionStatus.Running : SessionStatus.Idle, null, null, default).ConfigureAwait(false);
        }
    }

    /// <summary>A message typed in the terminal follows the same rules as one from the chat: nobody else may write in the workspace meanwhile.</summary>
    private async Task OnTurnRequestedAsync(Live live, string text)
    {
        if (live.Agent is not { } agent)
        {
            return;
        }

        if (await RefuseTypedTurnAsync(live).ConfigureAwait(false) is { } refusal)
        {
            await agent.AnswerTurnAsync(refusal).ConfigureAwait(false);
            await EmitAsync(live, "notice", new
            {
                text = "The message in the terminal was not sent. " + refusal,
            }, persist: false, default).ConfigureAwait(false);
            return;
        }

        live.IdleTimer?.Dispose();
        live.TurnActive = true;
        live.WaitingForLease = false;
        live.ResetTurnTelemetry(Now());
        _lastAssistantText.Remove(live);
        var id = Ulid.NewUlid(time.GetUtcNow());
        var content = redactor.Redact(text);
        await db.WriteAsync((c, tx) => InsertMessageAsync(c, tx, id, live.Id, live.Seq + 1, "user", content, "complete", Now(), default)).ConfigureAwait(false);
        live.LastDispatchedMessageId = id;
        await SaveCheckpointAsync(live).ConfigureAwait(false);
        await EmitAsync(live, "userMessage", new
        {
            messageId = id,
            text = content,
            status = "complete",
            steered = false,
        }, persist: false, default).ConfigureAwait(false);
        await SetLiveStatusAsync(live, SessionStatus.Running, null, null, default).ConfigureAwait(false);
        await agent.AnswerTurnAsync(null).ConfigureAwait(false);
    }

    private async Task<string?> RefuseTypedTurnAsync(Live live)
    {
        if (live.StopStatus is not null)
        {
            return "This chat is ending.";
        }

        if (live.TicketId is { } ticketId)
        {
            try
            {
                await CheckChatAsync(ticketId, live.Mode, CancellationToken.None).ConfigureAwait(false);
            }
            catch (SessionException ex)
            {
                return ex.Message;
            }
        }
        else if (await projects.GetAsync(live.ProjectId, CancellationToken.None).ConfigureAwait(false) is null)
        {
            return "Project not found.";
        }

        if (live.Mode != AgentMode.Write || live.HoldsWorkspaceLease)
        {
            return null;
        }

        if (await leases.TryAcquireAsync(live.Workspace, "session", live.Id, live.TicketId).ConfigureAwait(false) is not null)
        {
            return "Another agent writes in this workspace. Wait for it, or pause the workflow first.";
        }

        live.HoldsWorkspaceLease = true;
        return null;
    }
}
