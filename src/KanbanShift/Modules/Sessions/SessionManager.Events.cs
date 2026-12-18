using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Sessions;

internal sealed partial class SessionManager
{
    // ================================================================ events (caller holds the session gate)

    private async Task HandleEventAsync(Live live, AgentEvent e)
    {
        switch (e.Kind)
        {
            case AgentEventKind.Started:
                if (!string.IsNullOrWhiteSpace(e.Model))
                {
                    live.Model = e.Model;
                }

                await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
                    "UPDATE agent_sessions SET cli_session_id = COALESCE(@cli, cli_session_id), model = COALESCE(@model, model) WHERE id = @id", new
                    {
                        id = live.Id,
                        cli = e.CliSessionId,
                        model = e.Model,
                    }, tx))).ConfigureAwait(false);
                await EmitAsync(live, "started", new
                {
                    model = e.Model,
                }, persist: true, default).ConfigureAwait(false);
                summaryTracker.OnStarted(live.Id, live.ProjectId, live.TicketId, live.Kind, live.Model, live.Effort, live.Mode, live.WorkflowStep);
                break;
            case AgentEventKind.MessageDelta:
                await OnDeltaAsync(live, e.Text ?? string.Empty).ConfigureAwait(false);
                break;
            case AgentEventKind.MessageCompleted:
                await OnMessageCompletedAsync(live, redactor.Redact(e.Text)).ConfigureAwait(false);
                break;
            case AgentEventKind.ToolStarted:
                var redactedInput = RedactJson(e.Input);
                if (live.Agent?.Capabilities.ApprovalRequests == false
                    || (live.Kind == ProviderKind.GeminiCli && live.ApprovalMode == ApprovalMode.ReadOnly))
                {
                    // Headless tool events are observations, never pending host approvals.
                    var context = await PolicyContextAsync(live, default).ConfigureAwait(false);
                    var policy = PermissionPolicy.Evaluate(e.ToolName, e.Input, context);
                    if (policy.Verdict != PolicyVerdict.Allow || !PermissionPolicy.IsReadOnlyTool(e.ToolName))
                    {
                        var policyReason = policy.Verdict == PolicyVerdict.Deny
                            ? policy.Reason
                            : "Only read-only tools are permitted without host approval.";
                        var requestId = e.CallId ?? Ulid.NewUlid(time.GetUtcNow());
                        await InsertApprovalRequestAsync(live, requestId, e.ToolName, redactedInput, "denied", "policy", policyReason, resolved: true)
                            .ConfigureAwait(false);
                        await EmitAsync(live, "policyDenied", new
                        {
                            requestId,
                            callId = e.CallId,
                            toolName = e.ToolName,
                            input = redactedInput,
                            reason = redactor.Redact(policyReason),
                        }, persist: true, default).ConfigureAwait(false);
                    }
                }

                await EmitAsync(live, "toolStarted", new
                {
                    callId = e.CallId,
                    name = e.ToolName,
                    input = redactedInput,
                }, persist: true, default).ConfigureAwait(false);
                summaryTracker.OnToolStarted(live.Id, live.ProjectId, live.TicketId, live.Kind, live.Model, live.Effort, live.Mode, live.WorkflowStep,
                    e.ToolName, redactedInput);
                break;
            case AgentEventKind.ToolCompleted:
                var toolOutput = Truncate(redactor.Redact(e.Text), ToolOutputLimit);
                await EmitAsync(live, "toolCompleted", new
                {
                    callId = e.CallId,
                    output = toolOutput,
                    isError = e.IsError == true,
                }, persist: true, default).ConfigureAwait(false);
                summaryTracker.OnToolCompleted(live.Id, live.ProjectId, live.TicketId, live.Kind, live.Model, live.Effort, live.Mode, live.WorkflowStep,
                    toolOutput, e.IsError == true);
                break;
            case AgentEventKind.ApprovalRequested:
                await OnApprovalRequestedAsync(live, e).ConfigureAwait(false);
                break;
            case AgentEventKind.Usage:
                var usageNode = RedactJson(e.Usage);
                await EmitAsync(live, "usage", new
                {
                    usage = usageNode,
                }, persist: true, default).ConfigureAwait(false);
                summaryTracker.OnUsage(live.Id, live.ProjectId, live.TicketId, live.Kind, live.Model, live.Effort, live.Mode, live.WorkflowStep, usageNode);
                break;
            case AgentEventKind.Quota when e.Quota is { } quota:
                await providers.ReportQuotaAsync(live.Kind, quota).ConfigureAwait(false);
                await EmitAsync(live, "quota", new
                {
                    provider = live.Kind,
                    quota,
                }, persist: false, default).ConfigureAwait(false);
                break;
            case AgentEventKind.TurnCompleted:
                await OnTurnCompletedAsync(live, e).ConfigureAwait(false);
                break;
            case AgentEventKind.Error:
                await EmitAsync(live, "error", new
                {
                    code = e.Code,
                    message = redactor.Redact(e.Text),
                }, persist: true, default).ConfigureAwait(false);
                if (e.Code is "auth_source_mismatch")
                {
                    live.StopStatus = SessionStatus.Failed;
                    live.StopCode = e.Code;
                    live.StopDetail = e.Text;
                }

                break;
            default:
                break;
        }
    }

    private async Task OnDeltaAsync(Live live, string rawText)
    {
        if (string.IsNullOrEmpty(rawText))
        {
            return;
        }

        if (live.PartialId is null)
        {
            live.PartialId = Ulid.NewUlid(time.GetUtcNow());
            live.PartialSeqFirst = live.Seq + 1;
            live.PartialCreatedAt = Now();
            live.Partial.Clear();
            live.StreamRedactor.Reset();
            live.FlushedLength = -1;
        }

        live.Partial.Append(rawText);
        var safeDelta = live.StreamRedactor.Feed(rawText);
        if (safeDelta.Length > 0)
        {
            await EmitAsync(live, "delta", new
            {
                messageId = live.PartialId,
                text = safeDelta,
            }, persist: false, default).ConfigureAwait(false);
            summaryTracker.OnMessageText(live.Id, live.ProjectId, live.TicketId, live.Kind, live.Model, live.Effort, live.Mode, live.WorkflowStep,
                live.Partial.ToString());
        }

        if (live.Partial.Length - Math.Max(live.FlushedLength, 0) >= FlushBytes)
        {
            await FlushPartialAsync(live, complete: false, default).ConfigureAwait(false);
        }
    }

    private async Task FlushStreamingTailAsync(Live live, CancellationToken ct)
    {
        var tail = live.StreamRedactor.Flush();
        if (tail.Length > 0 && live.PartialId is { } id)
        {
            await EmitAsync(live, "delta", new
            {
                messageId = id,
                text = tail,
            }, persist: false, ct).ConfigureAwait(false);
        }
    }

    private async Task OnMessageCompletedAsync(Live live, string text)
    {
        if (live.PartialId is null)
        {
            live.PartialId = Ulid.NewUlid(time.GetUtcNow());
            live.PartialSeqFirst = live.Seq + 1;
            live.PartialCreatedAt = Now();
            live.FlushedLength = -1;
        }

        // The completed text is authoritative; drop any buffered streaming tail before finalizing.
        live.StreamRedactor.Reset();
        live.Partial.Clear();
        live.Partial.Append(text);
        var id = live.PartialId;
        await EmitAsync(live, "message", new
        {
            messageId = id,
            text,
        }, persist: false, default).ConfigureAwait(false);
        summaryTracker.OnMessageText(live.Id, live.ProjectId, live.TicketId, live.Kind, live.Model, live.Effort, live.Mode, live.WorkflowStep, text);
        await FlushPartialAsync(live, complete: true, default).ConfigureAwait(false);
    }

    private async Task FlushPartialAsync(Live live, bool complete, CancellationToken ct)
    {
        if (live.PartialId is not { } id)
        {
            return;
        }

        if (!complete && live.FlushedLength == live.Partial.Length)
        {
            return;
        }

        var content = redactor.Redact(live.Partial.ToString());
        var now = Now();
        await db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO session_messages(id, session_id, seq_first, seq_last, role, content, status, created_at, completed_at)
                VALUES (@id, @session, @first, @last, 'assistant', @content, @status, @created, @completed)
                ON CONFLICT(id) DO UPDATE SET seq_last = excluded.seq_last, content = excluded.content, status = excluded.status,
                    completed_at = excluded.completed_at
                """, new
                {
                    id,
                    session = live.Id,
                    first = live.PartialSeqFirst,
                    last = live.Seq,
                    content,
                    status = complete ? "complete" : "partial",
                    created = live.PartialCreatedAt,
                    completed = complete ? now : (long?)null,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            await c.ExecuteAsync(new CommandDefinition("UPDATE agent_sessions SET last_seq = MAX(last_seq, @seq) WHERE id = @id", new
            {
                id = live.Id,
                seq = live.Seq,
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        live.FlushedLength = live.Partial.Length;
        if (complete)
        {
            live.PartialId = null;
            live.Partial.Clear();
            live.StreamRedactor.Reset();
            live.FlushedLength = -1;
        }
    }

    private async Task OnApprovalRequestedAsync(Live live, AgentEvent e)
    {
        var requestId = e.RequestId ?? Ulid.NewUlid(time.GetUtcNow());
        var input = RedactJson(e.Input);
        var context = await PolicyContextAsync(live, default).ConfigureAwait(false);
        var policy = PermissionPolicy.Evaluate(e.ToolName, e.Input, context);
        if (policy.Verdict != PolicyVerdict.Ask)
        {
            await DecideByPolicyAsync(live, requestId, e, input, policy).ConfigureAwait(false);
            return;
        }

        await InsertApprovalRequestAsync(live, requestId, e.ToolName, input, "pending", null, policy.Reason, resolved: false).ConfigureAwait(false);
        var rememberKind = PermissionPolicy.IsShellTool(e.ToolName) ? PermissionRuleKind.Command : PermissionRuleKind.Tool;
        var rememberPatterns = live.TicketId is not null ? PermissionPolicy.RulePatterns(e.ToolName, input, context) : [];
        var canRemember = rememberPatterns.Count > 0 && rememberPatterns.All(p => PermissionRules.CanStore(rememberKind, p, context.DisabledBuiltInRules));
        var redactedDescription = e.Description is null ? null : redactor.Redact(e.Description);
        var redactedReason = redactor.Redact(policy.Reason);
        live.PendingApproval = new PendingApprovalDto(
            requestId,
            e.ToolName,
            redactedDescription,
            input is null ? null : JsonSerializer.SerializeToElement(input, EventEnvelope.Json),
            redactedReason,
            canRemember,
            Now());
        await EmitAsync(live, "approvalRequested", new
        {
            requestId,
            toolName = e.ToolName,
            callId = e.CallId,
            input,
            description = redactedDescription,
            reason = redactedReason,
            canRemember,
        }, persist: true, default).ConfigureAwait(false);
        summaryTracker.OnApprovalRequested(live.Id, live.ProjectId, live.TicketId, live.Kind, live.Model, live.Effort, live.Mode, live.WorkflowStep,
            e.ToolName, input, e.Description);
        await SetLiveStatusAsync(live, SessionStatus.AwaitingApproval, null, null, default).ConfigureAwait(false);
    }

    /// <summary>D15 tiers 1 and 3: answered at once, recorded for audit; a denial is also shown in the chat.</summary>
    private async Task DecideByPolicyAsync(Live live, string requestId, AgentEvent e, JsonNode? input, PolicyDecision policy)
    {
        var allow = policy.Verdict == PolicyVerdict.Allow;
        await InsertApprovalRequestAsync(live, requestId, e.ToolName, input, allow ? "allowed" : "denied", "policy", policy.Reason, resolved: true)
            .ConfigureAwait(false);
        try
        {
            await live.Agent!.ResolveApprovalAsync(requestId, allow ? ApprovalDecision.Allow : ApprovalDecision.Deny,
                allow ? null : "KanbanShift permission policy: " + policy.Reason, default).ConfigureAwait(false);
        }
        catch (AgentStartException ex)
        {
            log.LogWarning("Could not answer a permission request of session {Session}: {Message}", live.Id, ex.Message);
        }

        if (!allow)
        {
            await EmitAsync(live, "policyDenied", new
            {
                requestId,
                toolName = e.ToolName,
                callId = e.CallId,
                input,
                reason = redactor.Redact(policy.Reason),
            }, persist: true, default).ConfigureAwait(false);
        }
    }

    private async Task<PolicyContext> PolicyContextAsync(Live live, CancellationToken ct)
    {
        var approved = new List<string>();
        foreach (var source in approvedCommandSources)
        {
            approved.AddRange(await source.ApprovedCommandsAsync(live.ProjectId, ct).ConfigureAwait(false));
        }

        var rules = await permissionRules.ForSessionAsync(live.ProjectId, live.TicketId, ct).ConfigureAwait(false);
        var disabledBuiltInRules = await permissionRules.GetDisabledBuiltInRulesAsync(live.ProjectId, ct).ConfigureAwait(false);
        var effectiveMode = live.Mode == AgentMode.Write ? live.ApprovalMode : ApprovalMode.ReadOnly;
        return new PolicyContext(live.Workspace, approved, rules, effectiveMode, disabledBuiltInRules);
    }

    private async Task OnTurnCompletedAsync(Live live, AgentEvent e)
    {
        await FlushStreamingTailAsync(live, default).ConfigureAwait(false);
        await FlushPartialAsync(live, complete: true, default).ConfigureAwait(false);
        live.TurnActive = false;
        var usage = RedactJson(e.Usage);
        var message = e.IsError == true ? redactor.Redact(e.Text) : null;
        var structured = RedactJson(e.Structured);
        await EmitAsync(live, "turnCompleted", new
        {
            status = e.Status,
            code = e.Code,
            message,
            structured,
            usage,
        }, persist: true, default).ConfigureAwait(false);

        if (usage is not null)
        {
            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("UPDATE agent_sessions SET usage_json = @usage WHERE id = @id", new
            {
                id = live.Id,
                usage = usage.ToJsonString(),
            }, tx))).ConfigureAwait(false);
            summaryTracker.OnUsage(live.Id, live.ProjectId, live.TicketId, live.Kind, live.Model, live.Effort, live.Mode, live.WorkflowStep, usage);
        }

        if (e.Code == "auth_expired")
        {
            // D5: stop this session. Mark the provider first: the workflow then re-checks the sign-in with the provider's own
            // status command and retries the step only if the CLI still reports signed in; otherwise the user signs in again.
            await providers.MarkAuthExpiredAsync(live.Kind, e.Text ?? "Sign-in expired.").ConfigureAwait(false);
            await PublishTurnCompletedAsync(live, e, message, structured).ConfigureAwait(false);
            live.StopStatus = SessionStatus.Failed;
            live.StopCode = "auth_expired";
            live.StopDetail = StopDetailFor(live.Kind, "auth_expired");
            _ = Task.Run(() => DisposeAgentAsync(live), CancellationToken.None);
            return;
        }

        if (e.Code is "rate_limited" or "provider_policy")
        {
            await PublishTurnCompletedAsync(live, e, message, structured).ConfigureAwait(false);
            // D5: a usage limit or a refusal by the provider stops the session and waits for the user. Never retried,
            // never switched to API billing behind the user's back; queued messages stay queued.
            live.StopStatus = SessionStatus.Failed;
            live.StopCode = e.Code;
            live.StopDetail = StopDetailFor(live.Kind, e.Code);
            _ = Task.Run(() => DisposeAgentAsync(live), CancellationToken.None);
            return;
        }

        // F-11: if a user queued a follow-up (or Stop & send interrupted the turn with a queued replacement),
        // dispatch that follow-up BEFORE publishing SessionEventTypes.TurnCompleted so the workflow engine does not
        // close the session mid-turn.
        var canDrainQueue = e.Status == "interrupted" || (e.IsError != true && e.Status is "completed" or "success" or null);
        if (canDrainQueue && await HasQueuedMessagesAsync(live.Id).ConfigureAwait(false))
        {
            if (!await ApplyPendingApprovalModeAsync(live, default).ConfigureAwait(false))
            {
                const string modeDetail = "Could not apply the requested approval mode; queued turns were held back.";
                await PublishTurnCompletedAsync(live, new AgentEvent(AgentEventKind.TurnCompleted)
                {
                    Status = "failed",
                    IsError = true,
                    Code = "approval_mode_failed",
                    Text = modeDetail,
                }, modeDetail, null).ConfigureAwait(false);
                await SetLiveStatusAsync(live, SessionStatus.Idle, "approval_mode_failed", modeDetail, default).ConfigureAwait(false);
                ArmIdleTimer(live);
                return;
            }

            await DispatchNextAsync(live, default).ConfigureAwait(false);
            return;
        }

        await PublishTurnCompletedAsync(live, e, message, structured).ConfigureAwait(false);
        if (!await ApplyPendingApprovalModeAsync(live, default).ConfigureAwait(false))
        {
            await SetLiveStatusAsync(live, SessionStatus.Idle, "approval_mode_failed",
                "Could not apply the requested approval mode; queued turns were held back.", default).ConfigureAwait(false);
            ArmIdleTimer(live);
            return;
        }

        await DispatchNextAsync(live, default).ConfigureAwait(false);
    }

    private async Task<bool> HasQueuedMessagesAsync(string sessionId)
    {
        await using var c = await db.OpenReadAsync().ConfigureAwait(false);
        return await c.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS(SELECT 1 FROM session_messages WHERE session_id = @id AND status = 'queued')", new
            {
                id = sessionId,
            })).ConfigureAwait(false);
    }

    private async Task PublishTurnCompletedAsync(Live live, AgentEvent e, string? redactedErrorMessage, JsonNode? redactedStructured)
    {
        // Persisted (outbox) so the workflow engine gets the step result even if it is busy or the app restarts.
        await db.WriteAsync((c, tx) => EventStore.AppendAsync(c, tx, EventEnvelope.Create(SessionEventTypes.TurnCompleted, new
        {
            sessionId = live.Id,
            status = e.Status,
            isError = e.IsError == true,
            code = e.Code,
            message = redactedErrorMessage,
            structured = redactedStructured,
        }, live.ProjectId, live.TicketId, live.Id, at: time.GetUtcNow()))).ConfigureAwait(false);
        outbox.Notify();
    }

    internal static string StopDetailFor(ProviderKind kind, string code)
    {
        if (kind == ProviderKind.GeminiCli)
        {
            return code switch
            {
                "auth_expired" => "Gemini CLI sign-in expired. Re-authenticate using the official gemini CLI in your terminal inside KanbanShift's isolated provider home (GEMINI_CLI_HOME), then send a message to continue.",
                "rate_limited" => "The provider's usage limit was reached. KanbanShift does not retry on its own: wait for the limit to reset, then send a message to continue.",
                _ => "The provider refused requests from this account. Check the provider's usage policy; KanbanShift does not switch billing or retry automatically.",
            };
        }

        return code switch
        {
            "auth_expired" => "The provider sign-in expired. Sign in again from Settings → Providers, then send a message to continue.",
            "rate_limited" => "The provider's usage limit was reached. KanbanShift does not retry on its own: send a message after the limit resets, "
                              + "or use an API key profile (Settings → Providers) if you prefer.",
            _ => "The provider refused requests from this account. Check the provider's usage policy. KanbanShift does not switch to "
                 + "API billing for you; you can choose an API key profile in Settings → Providers.",
        };
    }

    /// <summary>Sends the oldest queued user message, or marks the session idle (and arms the idle timeout).</summary>
    private async Task DispatchNextAsync(Live live, CancellationToken ct)
    {
        if (live.TurnActive || live.Agent is not { } agent || live.StopStatus is not null || live.Finished)
        {
            return;
        }

        if (live.PendingApprovalMode is not null
            && !await ApplyPendingApprovalModeAsync(live, ct).ConfigureAwait(false))
        {
            await SetLiveStatusAsync(live, SessionStatus.Idle, "approval_mode_failed",
                "Could not apply the requested approval mode; queued turns were held back.", ct).ConfigureAwait(false);
            ArmIdleTimer(live);
            return;
        }

        MessageRow? next;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            next = await c.QueryFirstOrDefaultAsync<MessageRow>(new CommandDefinition(
                """
                SELECT id, seq_first, seq_last, role, content, status, created_at, completed_at FROM session_messages
                WHERE session_id = @id AND status = 'queued' ORDER BY seq_first, created_at LIMIT 1
                """, new
                {
                    id = live.Id,
                }, cancellationToken: ct)).ConfigureAwait(false);
        }

        if (next is null)
        {
            await SetLiveStatusAsync(live, SessionStatus.Idle, null, null, ct).ConfigureAwait(false);
            ArmIdleTimer(live);
            return;
        }

        live.IdleTimer?.Dispose();
        live.TurnActive = true;
        await SetLiveStatusAsync(live, SessionStatus.Running, null, null, ct).ConfigureAwait(false);
        try
        {
            await agent.SendAsync(next.Content, ct).ConfigureAwait(false);
        }
        catch (AgentStartException ex)
        {
            live.TurnActive = false;
            var detail = redactor.Redact(ex.Message);
            await EmitAsync(live, "error", new
            {
                code = ex.Code,
                message = detail,
            }, persist: true, ct).ConfigureAwait(false);
            live.StopStatus = SessionStatus.Failed;
            live.StopCode = ex.Code;
            live.StopDetail = detail;
            _ = Task.Run(() => DisposeAgentAsync(live), CancellationToken.None);
            return;
        }

        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE session_messages SET status = 'complete', completed_at = @now WHERE id = @id", new
            {
                id = next.Id,
                now = Now(),
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
        await EmitAsync(live, "userMessageSent", new
        {
            messageId = next.Id,
        }, persist: false, ct).ConfigureAwait(false);
    }

    private void ArmIdleTimer(Live live)
    {
        live.IdleTimer?.Dispose();
        live.IdleTimer = time.CreateTimer(_ => _ = Task.Run(() => OnIdleTimeoutAsync(live)), null, options.IdleTimeout, Timeout.InfiniteTimeSpan);
    }

    private async Task OnIdleTimeoutAsync(Live live)
    {
        var gate = Gate(live.Id);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (live.Finished || live.TurnActive || live.Status != SessionStatus.Idle || live.StopStatus is not null)
            {
                return;
            }

            live.StopStatus = SessionStatus.Completed;
            live.StopCode = "idle_timeout";
            live.StopDetail = "Stopped after being idle. Send a message to continue the conversation.";
        }
        finally
        {
            gate.Release();
        }

        await DisposeAgentAsync(live).ConfigureAwait(false);
    }

    private async Task SendLiveAsync(Live live, string text, MessageDelivery delivery, CancellationToken ct)
    {
        var agent = live.Agent;
        var running = live.TurnActive && agent is not null;
        if (running && delivery == MessageDelivery.Steer && agent!.Capabilities.LiveSteering == SteeringMode.Inject
            && live.Status == SessionStatus.Running)
        {
            try
            {
                await agent.SteerAsync(text, ct).ConfigureAwait(false);
            }
            catch (AgentStartException ex)
            {
                throw new SessionException(ex.Code, ex.Message);
            }

            var id = Ulid.NewUlid(time.GetUtcNow());
            await db.WriteAsync((c, tx) => InsertMessageAsync(c, tx, id, live.Id, live.Seq + 1, "user", text, "complete", Now(), ct), ct)
                .ConfigureAwait(false);
            await EmitAsync(live, "userMessage", new
            {
                messageId = id,
                text,
                status = "complete",
                steered = true,
            }, persist: false, ct).ConfigureAwait(false);
            return;
        }

        var queuedId = Ulid.NewUlid(time.GetUtcNow());
        await db.WriteAsync((c, tx) => InsertMessageAsync(c, tx, queuedId, live.Id, live.Seq + 1, "user", text, "queued", Now(), ct), ct)
            .ConfigureAwait(false);
        await EmitAsync(live, "userMessage", new
        {
            messageId = queuedId,
            text,
            status = "queued",
            steered = false,
        }, persist: false, ct).ConfigureAwait(false);
        if (running && delivery == MessageDelivery.Interrupt)
        {
            await agent!.InterruptAsync(ct).ConfigureAwait(false);
            return;
        }

        await DispatchNextAsync(live, ct).ConfigureAwait(false);
    }

    private async Task AddQueuedMessageAsync(SessionRow row, string text, CancellationToken ct)
    {
        await db.WriteAsync(async (c, tx) =>
        {
            var seq = await c.ExecuteScalarAsync<long>(new CommandDefinition(
                "UPDATE agent_sessions SET last_seq = last_seq + 1 WHERE id = @id RETURNING last_seq", new
                {
                    id = row.Id,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            await InsertMessageAsync(c, tx, Ulid.NewUlid(time.GetUtcNow()), row.Id, seq, "user", text, "queued", Now(), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>D17: records why a queued session waits (its status code) and announces it once per change.</summary>
    private async Task MarkQueuedAsync(SessionRow row, string code, string? detail = null)
    {
        if (row.Status_Code == code && row.Status_Detail == detail)
        {
            return;
        }

        await db.WriteAsync(async (c, tx) =>
        {
            var n = await c.ExecuteAsync(new CommandDefinition(
                "UPDATE agent_sessions SET status_code = @code, status_detail = @detail WHERE id = @id AND status = 'queued' AND (status_code IS NOT @code OR status_detail IS NOT @detail)", new
                {
                    id = row.Id,
                    code,
                    detail,
                }, tx)).ConfigureAwait(false);
            if (n > 0)
            {
                await AppendChangedAsync(c, tx, row.Id, row.Project_Id, row.Ticket_Id, "queued", code, default, detail).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
        outbox.Notify();
        summaryTracker.OnStatusChanged(row.Id, row.Project_Id, row.Ticket_Id, KindOf(row.Provider_Kind), row.Model, row.Effort, ModeOf(row.Mode),
            row.Workflow_Step, SessionStatus.Queued, code, null);
    }

    /// <summary>A finished session continues: its CLI session is resumed with the new message queued.</summary>
    private async Task RequeueAsync(SessionRow row, string text, CancellationToken ct)
    {
        await db.WriteAsync(async (c, tx) =>
        {
            if (row.Ticket_Id is not null)
            {
                var busy = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                    "SELECT id FROM agent_sessions WHERE ticket_id = @ticket AND id <> @id AND status IN @active LIMIT 1", new
                    {
                        ticket = row.Ticket_Id,
                        id = row.Id,
                        active = ActiveStatuses,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                if (busy is not null)
                {
                    throw new SessionException("ticket_busy", "Another agent session is active on this ticket.");
                }
            }

            var seq = await c.ExecuteScalarAsync<long>(new CommandDefinition(
                """
                UPDATE agent_sessions SET last_seq = last_seq + 1, status = 'queued', status_code = NULL, status_detail = NULL,
                    queued_at = @now, ended_at = NULL
                WHERE id = @id RETURNING last_seq
                """, new
                {
                    id = row.Id,
                    now = Now(),
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            await InsertMessageAsync(c, tx, Ulid.NewUlid(time.GetUtcNow()), row.Id, seq, "user", text, "queued", Now(), ct).ConfigureAwait(false);
            await AppendChangedAsync(c, tx, row.Id, row.Project_Id, row.Ticket_Id, "queued", null, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        outbox.Notify();
        summaryTracker.OnStatusChanged(row.Id, row.Project_Id, row.Ticket_Id, KindOf(row.Provider_Kind), row.Model, row.Effort, ModeOf(row.Mode),
            row.Workflow_Step, SessionStatus.Queued, null, null);
    }
}
