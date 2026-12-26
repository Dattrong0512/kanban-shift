using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Sessions;

internal sealed partial class SessionManager
{
    // ================================================================ queue & launch

    private async Task PumpQueueAsync()
    {
        if (_stopping)
        {
            return;
        }

        await RequestTiming.WaitForLockAsync(_slotLock).ConfigureAwait(false);
        try
        {
            while (!_stopping)
            {
                var snapshot = await slots.GetSnapshotAsync().ConfigureAwait(false);

                // FIFO, scanning across ordered keyset pages so blocked sessions on earlier pages never starve eligible ones behind them.
                var pageSize = Math.Max(1, options.QueueScanPageSize);
                long? lastQueuedAt = null;
                string? lastId = null;
                var statuses = await providers.ListAsync().ConfigureAwait(false);
                SessionRow? next = null;
                var subscription = false;
                while (next is null)
                {
                    List<SessionRow> page;
                    await using (var c = await db.OpenReadAsync().ConfigureAwait(false))
                    {
                        var sql = lastId is null
                            ? $"SELECT {SessionColumns} FROM agent_sessions WHERE status = 'queued' ORDER BY queued_at, id LIMIT @limit"
                            : $"SELECT {SessionColumns} FROM agent_sessions WHERE status = 'queued' AND (queued_at > @lastQueuedAt OR (queued_at = @lastQueuedAt AND id > @lastId)) ORDER BY queued_at, id LIMIT @limit";
                        page = [.. await c.QueryAsync<SessionRow>(new CommandDefinition(sql, new
                        {
                            lastQueuedAt,
                            lastId,
                            limit = pageSize,
                        })).ConfigureAwait(false)];
                    }

                    if (page.Count == 0)
                    {
                        break;
                    }

                    foreach (var candidate in page)
                    {
                        if (_live.ContainsKey(candidate.Id))
                        {
                            continue;
                        }

                        // D17: read-only workflow steps never modify workspace files. Explain can run even while another
                        // ticket holds a shared workspace; read-only Plan / CodeReview can run alongside the
                        // same ticket's open terminal without falsely pausing the workflow, while still waiting when
                        // another ticket holds the shared workspace writer lease.
                        var isReadOnlyExplain = candidate is { Workflow_Step: "explain", Mode: "ask", Approval_Mode: "readOnly" };
                        var isReadOnlyStep = candidate is { Approval_Mode: "readOnly", Mode: "ask" or "review", Workflow_Step: "explain" or "plan" or "codeReview" };
                        var hadLease = false;
                        if (!isReadOnlyExplain && (candidate.Mode == "write" || candidate.Workflow_Step is not null))
                        {
                            var existingHolder = await leases.HolderAsync(candidate.Workspace_Path).ConfigureAwait(false);
                            hadLease = existingHolder?.HolderId == candidate.Id;
                            var sameTicketTerminal = existingHolder is not null
                                && WorkspaceLeaseHolders.IsTerminal(existingHolder)
                                && !string.IsNullOrEmpty(candidate.Ticket_Id)
                                && string.Equals(existingHolder.TicketId, candidate.Ticket_Id, StringComparison.Ordinal);
                            if (existingHolder is not null
                                && existingHolder.HolderId != candidate.Id
                                && (candidate.Mode == "write"
                                    || (WorkspaceLeaseHolders.IsTerminal(existingHolder) && !(isReadOnlyStep && sameTicketTerminal))))
                            {
                                var leaseDetail = WorkspaceLeaseHolders.IsTerminal(existingHolder) ? "Terminal open · workflow paused" : null;
                                await MarkQueuedAsync(candidate, SessionQueueCodes.WorkspaceBusy, leaseDetail).ConfigureAwait(false);
                                continue;
                            }
                        }

                        if (snapshot.ActiveTotal >= snapshot.MaxConcurrent)
                        {
                            await MarkQueuedAsync(candidate, SessionQueueCodes.ConcurrencyLimit).ConfigureAwait(false);
                            continue;
                        }

                        var kind = KindOf(candidate.Provider_Kind);
                        var isSubscription = IsSubscription(statuses, kind, candidate.Profile_Id);
                        if (isSubscription && snapshot.ActiveSubscriptionCount(kind) >= snapshot.MaxPerSubscription)
                        {
                            await MarkQueuedAsync(candidate, SessionQueueCodes.SubscriptionLimit).ConfigureAwait(false);
                            continue;
                        }

                        if (candidate.Mode == "write")
                        {
                            var leaseHolder = await leases.TryAcquireAsync(candidate.Workspace_Path, "session", candidate.Id, candidate.Ticket_Id).ConfigureAwait(false);
                            if (leaseHolder is not null)
                            {
                                var leaseDetail = WorkspaceLeaseHolders.IsTerminal(leaseHolder) ? "Terminal open · workflow paused" : null;
                                await MarkQueuedAsync(candidate, SessionQueueCodes.WorkspaceBusy, leaseDetail).ConfigureAwait(false);
                                continue;
                            }
                        }

                        var acquired = await slots.TryAcquireAsync(candidate.Id, AgentSlotSource.Session, kind, isSubscription).ConfigureAwait(false);
                        if (!acquired.Acquired)
                        {
                            // A lease that a team handed over (D38) stays, or somebody else could write before this session starts.
                            if (candidate.Mode == "write" && !hadLease)
                            {
                                await leases.ReleaseAsync(candidate.Id).ConfigureAwait(false);
                            }

                            await MarkQueuedAsync(candidate, acquired.WaitCode ?? SessionQueueCodes.ConcurrencyLimit).ConfigureAwait(false);
                            continue;
                        }

                        next = candidate;
                        subscription = isSubscription;
                        break;
                    }

                    if (next is not null || page.Count < pageSize)
                    {
                        break;
                    }

                    var tail = page[^1];
                    lastQueuedAt = tail.Queued_At;
                    lastId = tail.Id;
                }

                if (next is null)
                {
                    return;
                }

                using var gateReference = _gates.Rent(next.Id);

                var gate = gateReference.Value;
                await RequestTiming.WaitForLockAsync(gate).ConfigureAwait(false);
                var started = false;
                try
                {
                    var row = await ReadRowAsync(next.Id, default).ConfigureAwait(false);
                    if (row is null || row.Status != "queued")
                    {
                        continue;
                    }

                    var live = NewLive(row, subscription, holdsLease: row.Mode == "write");
                    _live[row.Id] = live;
                    await SetLiveStatusAsync(live, SessionStatus.Starting, null, null, default).ConfigureAwait(false);
                    started = true;
                    _ = Task.Run(() => LaunchAsync(live, row));
                }
                finally
                {
                    if (!started)
                    {
                        _live.TryRemove(next.Id, out _);
                        slots.Release(next.Id);
                        await leases.ReleaseAsync(next.Id).ConfigureAwait(false);
                    }

                    gate.Release();
                }
            }
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            log.LogError(ex, "Could not start queued sessions.");
        }
        finally
        {
            _slotLock.Release();
        }
    }

    private Live NewLive(SessionRow row, bool subscription, bool holdsLease)
    {
        var mode = ModeOf(row.Mode);
        var approvalMode = mode == AgentMode.Write ? ApprovalPreferences.ModeOf(row.Approval_Mode) : ApprovalMode.ReadOnly;
        return new Live(row.Id, row.Project_Id, row.Ticket_Id, KindOf(row.Provider_Kind), options.RingCapacity, redactor)
        {
            Seq = row.Last_Seq,
            BaseSeq = row.Last_Seq,
            Subscription = subscription,
            Workspace = row.Workspace_Path,
            Mode = mode,
            Model = row.Model,
            Effort = row.Effort,
            WorkflowStep = row.Workflow_Step,
            IsLead = row.Agent_Role == AgentRoles.Lead,
            InTeam = row.Step_Group is not null,
            ApprovalMode = approvalMode,
            CliApprovalMode = approvalMode,
            ReopenedConversation = row.Cli_Session_Id is not null,
            HoldsWorkspaceLease = holdsLease,
        };
    }

    private async Task LaunchAsync(Live live, SessionRow row)
    {
        var ct = live.Life.Token;
        IAgentSession? agent = null;
        try
        {
            var mode = ModeOf(row.Mode);
            if (mode == AgentMode.Write && !string.IsNullOrWhiteSpace(row.Expected_Branch))
            {
                await VerifyExpectedBranchAsync(row.Workspace_Path, row.Expected_Branch, ct).ConfigureAwait(false);
            }

            var profile = await providers.ResolveAsync(live.Kind, row.Profile_Id, ct).ConfigureAwait(false);
            var access = mcp.Grant(live.Id, live.ProjectId, live.TicketId, row.Workflow_Step, row.Provider_Kind);
            var effectiveApproval = mode == AgentMode.Write ? live.ApprovalMode : ApprovalMode.ReadOnly;
            live.CliApprovalMode = effectiveApproval;
            var disabledBuiltInRules = await permissionRules.GetDisabledBuiltInRulesAsync(live.ProjectId, ct).ConfigureAwait(false);
            // Workflow steps keep the CLI's own limit; the setting is about chats.
            var autoCompact = row.Workflow_Step is null ? (await appSettings.GetAutoCompactAsync(ct).ConfigureAwait(false)).ThresholdTokens : null;
            var spec = new AgentSessionSpec(live.Id, row.Workspace_Path, mode, profile, row.Model ?? profile.Model, row.System_Prompt,
                row.Output_Schema, access.Endpoint, access.BearerToken, row.Cli_Session_Id, effectiveApproval, row.Effort)
            {
                DisabledBuiltInRules = disabledBuiltInRules,
                AutoCompactAtTokens = autoCompact,
                AllowedMcpTools = access.StepTools,

                // Its first start copies the conversation it was given. Later starts go on in the copy.
                Fork = row is { Agent_Role: AgentRoles.Reader, Cli_Session_Id: not null, Started_At: null },
                Chat = row is { Workflow_Step: null, Ticket_Id: { } ticketId } && await appSettings.UsesTerminalChatsAsync(ct).ConfigureAwait(false)
                    ? new ChatPlace(row.Project_Id, ticketId)
                    : null,
            };
            agent = await launcher.StartAsync(spec, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ex is AgentStartException { Code: AgentErrorCodes.ResumeNotFound } && await RestartAfterFailedLaunchAsync(live).ConfigureAwait(false))
            {
                return;
            }

            var (code, message) = ex switch
            {
                AgentStartException { Code: AgentErrorCodes.ResumeNotFound } a => (AgentErrorCodes.AgentError, a.Message),
                AgentStartException a => (a.Code, a.Message),
                ProviderException p => (p.Code, p.Message),
                OperationCanceledException => (live.StopCode ?? "cancelled", "The session was stopped before it started."),
                TimeoutException => ("start_timeout", "The agent did not respond in time while starting."),
                _ => ("start_failed", "The agent could not start: " + redactor.Redact(ex.Message)),
            };
            var status = ex is OperationCanceledException ? live.StopStatus ?? SessionStatus.Cancelled : SessionStatus.Failed;
            await FinishAsync(live, status, code, message).ConfigureAwait(false);
            return;
        }

        using var gateReference = _gates.Rent(live.Id);

        var gate = gateReference.Value;
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            live.Agent = agent;
            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
                "UPDATE agent_sessions SET cli_session_id = COALESCE(@cli, cli_session_id), started_at = @now, ended_at = NULL WHERE id = @id", new
                {
                    id = live.Id,
                    cli = agent.CliSessionId,
                    now = Now(),
                }, tx)), CancellationToken.None).ConfigureAwait(false);
            _ = Task.Run(() => PumpEventsAsync(live, agent));
            _ = Task.Run(() => FlushLoopAsync(live));
            if (live.StopStatus is not null)
            {
                _ = Task.Run(() => DisposeAgentAsync(live));
                return;
            }

            // Avoid flashing a spurious Starting -> Idle -> Running transition when messages are already queued for dispatch.
            if (!await HasQueuedMessagesAsync(live.Id).ConfigureAwait(false))
            {
                await SetLiveStatusAsync(live, SessionStatus.Idle, null, null, CancellationToken.None).ConfigureAwait(false);
            }

            if (!await ApplyPendingApprovalModeAsync(live, CancellationToken.None).ConfigureAwait(false))
            {
                await SetLiveStatusAsync(live, SessionStatus.Idle, "approval_mode_failed",
                    "Could not apply the requested approval mode; queued turns were held back.", CancellationToken.None).ConfigureAwait(false);
                await ReleaseIdleChatLeaseAsync(live).ConfigureAwait(false);
                ArmIdleTimer(live);
                return;
            }

            await DispatchNextAsync(live, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> RestartAfterFailedLaunchAsync(Live live)
    {
        using var gateReference = _gates.Rent(live.Id);
        var gate = gateReference.Value;
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (!await RestartWithoutResumeAsync(live).ConfigureAwait(false))
            {
                return false;
            }
        }
        finally
        {
            gate.Release();
        }

        await FinishAsync(live, SessionStatus.Completed, live.StopCode, null).ConfigureAwait(false);
        return true;
    }

    private async Task VerifyExpectedBranchAsync(string workspacePath, string expectedBranch, CancellationToken ct)
    {
        WorkingTreeStatus tree;
        try
        {
            tree = await workspaces.StatusAsync(workspacePath, ct).ConfigureAwait(false);
        }
        catch (WorkspaceException ex)
        {
            throw new AgentStartException("branch_changed", ex.Message);
        }

        if (tree.Detached || !string.Equals(tree.Branch, expectedBranch, StringComparison.Ordinal))
        {
            var actual = tree.Branch ?? "a detached HEAD";
            throw new AgentStartException("branch_changed",
                $"Workspace is on {actual} instead of expected branch {expectedBranch}. Check out {expectedBranch} and retry.");
        }
    }

    private async Task PumpEventsAsync(Live live, IAgentSession agent)
    {
        int? exitCode = null;
        try
        {
            await foreach (var e in agent.Events.ReadAllAsync().ConfigureAwait(false))
            {
                if (e.Kind == AgentEventKind.Exited)
                {
                    exitCode = e.ExitCode;
                    continue;
                }

                using var gateReference = _gates.Rent(live.Id);

                var gate = gateReference.Value;
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    await HandleEventAsync(live, e).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is SqliteException or AgentStartException or JsonException or InvalidOperationException)
                {
                    log.LogError(ex, "Session {Session}: failed to process a {Kind} event.", live.Id, e.Kind);
                }
                finally
                {
                    gate.Release();
                }
            }
        }
        finally
        {
            await (live.Leaving ? LeaveAsync(live) : FinishAfterExitAsync(live, exitCode)).ConfigureAwait(false);
            await agent.DisposeAsync().ConfigureAwait(false);
        }
    }

    private Task FinishAfterExitAsync(Live live, int? exitCode)
    {
        SessionStatus status;
        string? code;
        string? detail;
        if (live.StopStatus is { } stop)
        {
            (status, code, detail) = (stop, live.StopCode, live.StopDetail);
        }
        else if (live.TurnActive || live.Status == SessionStatus.AwaitingApproval)
        {
            var exitDetail = !string.IsNullOrWhiteSpace(live.LastErrorDetail)
                ? live.LastErrorDetail
                : $"The agent process exited unexpectedly (exit code {exitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}).";
            var exitCodeTag = !string.IsNullOrWhiteSpace(live.LastErrorCode) ? live.LastErrorCode : "process_exited";
            (status, code, detail) = (SessionStatus.Failed, exitCodeTag, exitDetail);
        }
        else
        {
            (status, code, detail) = (SessionStatus.Completed, null, null);
        }

        return FinishAsync(live, status, code, detail);
    }

    private async Task FlushLoopAsync(Live live)
    {
        using var timer = new PeriodicTimer(options.FlushInterval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(live.Life.Token).ConfigureAwait(false))
            {
                using var gateReference = _gates.Rent(live.Id);
                var gate = gateReference.Value;
                await gate.WaitAsync(live.Life.Token).ConfigureAwait(false);
                try
                {
                    await FlushPartialAsync(live, complete: false, default).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Session finished.
        }
    }

    private async Task FinishAsync(Live live, SessionStatus status, string? code, string? detail)
    {
        using var gateReference = _gates.Rent(live.Id);
        var gate = gateReference.Value;
        await gate.WaitAsync().ConfigureAwait(false);
        var shouldCleanup = false;
        var requeueAfterStop = false;
        try
        {
            if (live.Finished)
            {
                return;
            }

            live.Finished = true;
            live.PendingApproval = null;
            live.HoldsWorkspaceLease = false;
            live.WaitingForLease = false;
            requeueAfterStop = live.RequeueOnFinish && !_stopping;
            shouldCleanup = true;
            live.IdleTimer?.Dispose();
            await FlushReasoningTailAsync(live, default).ConfigureAwait(false);
            await FlushStreamingTailAsync(live, default).ConfigureAwait(false);
            await FlushPartialAsync(live, complete: false, default).ConfigureAwait(false);
            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
                "UPDATE approval_requests SET status = 'expired', resolved_at = @now WHERE session_id = @id AND status = 'pending'", new
                {
                    id = live.Id,
                    now = Now(),
                }, tx))).ConfigureAwait(false);
            if (requeueAfterStop)
            {
                await db.WriteAsync(async (c, tx) =>
                {
                    await c.ExecuteAsync(new CommandDefinition(
                        """
                        UPDATE agent_sessions SET status = 'queued', status_code = NULL, status_detail = NULL,
                            queued_at = @now, ended_at = NULL
                        WHERE id = @id
                        """, new
                        {
                            id = live.Id,
                            now = Now(),
                        }, tx)).ConfigureAwait(false);
                    await AppendChangedAsync(c, tx, live.Id, live.ProjectId, live.TicketId, "queued", null, default).ConfigureAwait(false);
                }).ConfigureAwait(false);
                outbox.Notify();
            }
            else
            {
                await SetLiveStatusAsync(live, status, code, detail is null ? null : redactor.Redact(detail), default, ended: true).ConfigureAwait(false);
            }
        }
        catch (SqliteException ex)
        {
            log.LogError(ex, "Session {Session}: could not record the end of the session.", live.Id);
        }
        finally
        {
            if (shouldCleanup)
            {
                mcp.Revoke(live.Id);
                _live.TryRemove(live.Id, out _);
                slots.Release(live.Id);
                await live.Life.CancelAsync().ConfigureAwait(false);
            }

            gate.Release();
        }

        try
        {
            if (live.LeaseHeir is not { } heir
                || !await leases.TransferAsync(live.Workspace, live.Id, heir, live.TicketId).ConfigureAwait(false))
            {
                await leases.ReleaseAsync(live.Id).ConfigureAwait(false);
            }
        }
        catch (SqliteException ex)
        {
            log.LogError(ex, "Session {Session}: could not release its workspace lease.", live.Id);
        }
        finally
        {
            live.Done.TrySetResult();
        }

        slots.Release(live.Id);
        await PumpQueueAsync().ConfigureAwait(false);
    }

    private async Task DisposeAgentAsync(Live live)
    {
        await live.Life.CancelAsync().ConfigureAwait(false);
        if (live.Agent is { } agent)
        {
            try
            {
                await agent.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
            {
                log.LogDebug("Session {Session}: agent dispose: {Type}", live.Id, ex.GetType().Name);
            }
        }
    }

    private static async Task WaitFinishedAsync(Live live, CancellationToken ct)
    {
        try
        {
            await live.Done.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The caller reports the session as it is; the restart recovery marks it interrupted later.
        }
    }
}
