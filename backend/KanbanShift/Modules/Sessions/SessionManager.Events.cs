using System.Runtime.CompilerServices;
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
    private const int TurnAssistantTextLimit = 1200;
    private readonly ConditionalWeakTable<Live, string> _lastAssistantText = new();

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
            case AgentEventKind.ReasoningDelta:
                await OnReasoningDeltaAsync(live, e.Text ?? string.Empty).ConfigureAwait(false);
                break;
            case AgentEventKind.MessageCompleted:
                await OnMessageCompletedAsync(live, redactor.Redact(e.Text)).ConfigureAwait(false);
                break;
            case AgentEventKind.ToolStarted:
                live.TurnToolCalls++;
                var toolKey = e.CallId ?? ("anon-" + live.TurnToolCalls);
                live.ActiveTools[toolKey] = Now();
                var redactedInput = RedactJson(e.Input);
                var actionType = ToolActionClassifier.Classify(e.ToolName, redactedInput);
                live.ActiveToolActions[toolKey] = actionType;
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
                    actionType,
                }, persist: true, default).ConfigureAwait(false);
                summaryTracker.OnToolStarted(live.Id, live.ProjectId, live.TicketId, live.Kind, live.Model, live.Effort, live.Mode, live.WorkflowStep,
                    e.ToolName, redactedInput);
                break;
            case AgentEventKind.ToolCompleted:
                var completedAction = RecordToolCompleted(live, e.CallId, Now())
                    ?? (string.IsNullOrWhiteSpace(e.ToolName) ? null : ToolActionClassifier.Classify(e.ToolName, RedactJson(e.Input)));
                var toolOutput = Truncate(redactor.Redact(e.Text), ToolOutputLimit);
                await EmitAsync(live, "toolCompleted", new
                {
                    callId = e.CallId,
                    output = toolOutput,
                    isError = e.IsError == true,
                    actionType = completedAction,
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
                var redactedError = redactor.Redact(e.Text);
                live.LastErrorCode = e.Code;
                live.LastErrorDetail = redactedError;
                await EmitAsync(live, "error", new
                {
                    code = e.Code,
                    message = redactedError,
                }, persist: true, default).ConfigureAwait(false);
                if (e.Code is "auth_source_mismatch")
                {
                    live.StopStatus = SessionStatus.Failed;
                    live.StopCode = e.Code;
                    live.StopDetail = redactedError;
                }
                else if (e.Code is "auth_expired")
                {
                    if (live.Subscription)
                    {
                        await providers.MarkAuthExpiredAsync(live.Kind, redactedError ?? "Sign-in expired.").ConfigureAwait(false);
                    }
                }

                break;
            default:
                break;
        }
    }

    private static ToolActionTypeDto? RecordToolCompleted(Live live, string? callId, long completedAtMs)
    {
        if (callId is not null)
        {
            live.ActiveToolActions.Remove(callId, out var action);
            if (live.ActiveTools.Remove(callId, out var startedAtMs) && completedAtMs >= startedAtMs)
            {
                live.ToolIntervals.Add((startedAtMs, completedAtMs));
            }

            return action;
        }

        if (live.ActiveTools.Count == 1)
        {
            var only = live.ActiveTools.First();
            live.ActiveTools.Remove(only.Key);
            live.ActiveToolActions.Remove(only.Key, out var action);
            if (completedAtMs >= only.Value)
            {
                live.ToolIntervals.Add((only.Value, completedAtMs));
            }

            return action;
        }

        return null;
    }

    private async Task OnReasoningDeltaAsync(Live live, string rawText)
    {
        if (string.IsNullOrEmpty(rawText))
        {
            return;
        }

        live.TurnFirstTokenAtMs ??= Now();
        var safeDelta = live.ReasoningRedactor.Feed(rawText);
        if (safeDelta.Length > 0)
        {
            await EmitAsync(live, "reasoningDelta", new
            {
                text = safeDelta,
            }, persist: false, default).ConfigureAwait(false);
        }
    }

    private async Task FlushReasoningTailAsync(Live live, CancellationToken ct)
    {
        var tail = live.ReasoningRedactor.Flush();
        if (tail.Length > 0)
        {
            await EmitAsync(live, "reasoningDelta", new
            {
                text = tail,
            }, persist: false, ct).ConfigureAwait(false);
        }
    }

    private async Task OnDeltaAsync(Live live, string rawText)
    {
        if (string.IsNullOrEmpty(rawText))
        {
            return;
        }

        await FlushReasoningTailAsync(live, default).ConfigureAwait(false);
        live.TurnFirstTokenAtMs ??= Now();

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
            if (!string.IsNullOrWhiteSpace(content))
            {
                _lastAssistantText.AddOrUpdate(live, content);
            }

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

    private sealed record TurnTelemetry(
        long? StartedAtMs,
        long? FirstTokenAtMs,
        long EndedAtMs,
        long? DurationApiMs,
        long? ModelMs,
        long? ToolMs,
        int ToolCalls,
        string OutcomeStatus,
        string? ErrorCode,
        string? Model);

    private static long? ExtractDurationApiMs(JsonNode? usage)
    {
        if (usage is not JsonObject obj)
        {
            return null;
        }

        var node = obj["durationApiMs"] ?? obj["duration_api_ms"];
        if (node is JsonValue v)
        {
            if (v.TryGetValue<long>(out var l))
            {
                return l;
            }

            if (v.TryGetValue<double>(out var d))
            {
                return (long)Math.Round(d);
            }
        }

        return null;
    }

    private static string ClassifyOutcomeStatus(AgentEvent e)
    {
        if (e.Status == "interrupted")
        {
            return "interrupted";
        }

        if (e.Code == "rate_limited")
        {
            return "rate_limited";
        }

        if (e.IsError == true || e.Status is not ("completed" or "success" or null))
        {
            return "error";
        }

        return "ok";
    }

    private async Task OnTurnCompletedAsync(Live live, AgentEvent e)
    {
        if (e.Code == AgentErrorCodes.ResumeNotFound)
        {
            if (await RestartWithoutResumeAsync(live).ConfigureAwait(false))
            {
                _ = Task.Run(() => DisposeAgentAsync(live), CancellationToken.None);
                return;
            }

            e = e with
            {
                Code = AgentErrorCodes.AgentError,
            };
        }

        await FlushReasoningTailAsync(live, default).ConfigureAwait(false);
        await FlushStreamingTailAsync(live, default).ConfigureAwait(false);
        await FlushPartialAsync(live, complete: true, default).ConfigureAwait(false);
        live.TurnActive = false;
        var endedAtMs = Now();
        var usage = RedactJson(e.Usage);
        var message = e.IsError == true ? redactor.Redact(e.Text) : null;
        var structured = RedactJson(e.Structured);
        var startedAtMs = live.TurnStartedAtMs;
        var firstTokenAtMs = live.TurnFirstTokenAtMs;
        var durationApiMs = e.DurationApiMs ?? ExtractDurationApiMs(usage);
        var toolCalls = live.TurnToolCalls;
        long? toolMs = startedAtMs is not null ? live.ComputeToolMs(endedAtMs) : null;
        long? modelMs = durationApiMs ?? (startedAtMs is { } sAt ? Math.Max(0L, (endedAtMs - sAt) - (toolMs ?? 0L)) : null);
        var outcomeStatus = ClassifyOutcomeStatus(e);
        var errorCode = outcomeStatus is "error" or "rate_limited" ? e.Code : null;
        var telemetry = new TurnTelemetry(
            startedAtMs,
            firstTokenAtMs,
            endedAtMs,
            durationApiMs,
            modelMs,
            toolMs,
            toolCalls,
            outcomeStatus,
            errorCode,
            live.Model);
        live.TurnStartedAtMs = null;
        live.TurnFirstTokenAtMs = null;
        live.TurnToolCalls = 0;

        await EmitAsync(live, "turnCompleted", new
        {
            status = e.Status,
            code = e.Code,
            message,
            structured,
            usage,
            startedAtMs = telemetry.StartedAtMs,
            firstTokenAtMs = telemetry.FirstTokenAtMs,
            endedAtMs = telemetry.EndedAtMs,
            durationApiMs = telemetry.DurationApiMs,
            modelMs = telemetry.ModelMs,
            toolMs = telemetry.ToolMs,
            toolCalls = telemetry.ToolCalls,
            outcomeStatus = telemetry.OutcomeStatus,
            errorCode = telemetry.ErrorCode,
            model = telemetry.Model,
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
            if (live.Subscription)
            {
                await providers.MarkAuthExpiredAsync(live.Kind, e.Text ?? "Sign-in expired.").ConfigureAwait(false);
            }

            await PublishTurnCompletedAsync(live, e, message, structured, telemetry).ConfigureAwait(false);
            live.StopStatus = SessionStatus.Failed;
            live.StopCode = "auth_expired";
            live.StopDetail = StopDetailFor(live.Kind, "auth_expired");
            _ = Task.Run(() => DisposeAgentAsync(live), CancellationToken.None);
            return;
        }

        if (e.Code is "rate_limited" or "provider_policy")
        {
            await PublishTurnCompletedAsync(live, e, message, structured, telemetry).ConfigureAwait(false);
            // D5: a usage limit or a refusal by the provider stops the session and waits for the user. Never retried,
            // never switched to API billing behind the user's back; queued messages stay queued.
            live.StopStatus = SessionStatus.Failed;
            live.StopCode = e.Code;
            live.StopDetail = StopDetailFor(live.Kind, e.Code);
            _ = Task.Run(() => DisposeAgentAsync(live), CancellationToken.None);
            return;
        }

        if (outcomeStatus == "ok" && live.Subscription)
        {
            // A real turn succeeded: clear any previously observed runtime auth expiry for this provider.
            await providers.MarkAuthConfirmedAsync(live.Kind).ConfigureAwait(false);
        }

        await ApplyPendingSettingsAsync(live, default).ConfigureAwait(false);

        // F-11: if a user queued a follow-up (or Stop & send interrupted the turn with a queued replacement),
        // dispatch that follow-up BEFORE publishing SessionEventTypes.TurnCompleted so the workflow engine does not
        // close the session mid-turn.
        var canDrainQueue = e.Status == "interrupted" || (e.IsError != true && e.Status is "completed" or "success" or null);
        if (canDrainQueue && await HasQueuedMessagesAsync(live.Id).ConfigureAwait(false))
        {
            if (live.NeedsRestartForSettings)
            {
                live.StopStatus = SessionStatus.Completed;
                live.StopCode = "settings_restart";
                live.NeedsRestartForSettings = false;
                live.RequeueOnFinish = true;
                _ = Task.Run(() => DisposeAgentAsync(live), CancellationToken.None);
                return;
            }

            if (!await ApplyPendingApprovalModeAsync(live, default).ConfigureAwait(false))
            {
                const string modeDetail = "Could not apply the requested approval mode; queued turns were held back.";
                await PublishTurnCompletedAsync(live, new AgentEvent(AgentEventKind.TurnCompleted)
                {
                    Status = "failed",
                    IsError = true,
                    Code = "approval_mode_failed",
                    Text = modeDetail,
                }, modeDetail, null, null).ConfigureAwait(false);
                await SetLiveStatusAsync(live, SessionStatus.Idle, "approval_mode_failed", modeDetail, default).ConfigureAwait(false);
                await ReleaseIdleChatLeaseAsync(live).ConfigureAwait(false);
                ArmIdleTimer(live);
                return;
            }

            await DispatchNextAsync(live, default).ConfigureAwait(false);
            return;
        }

        await PublishTurnCompletedAsync(live, e, message, structured, telemetry).ConfigureAwait(false);
        if (!await ApplyPendingApprovalModeAsync(live, default).ConfigureAwait(false))
        {
            await SetLiveStatusAsync(live, SessionStatus.Idle, "approval_mode_failed",
                "Could not apply the requested approval mode; queued turns were held back.", default).ConfigureAwait(false);
            await ReleaseIdleChatLeaseAsync(live).ConfigureAwait(false);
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

    private async Task PublishTurnCompletedAsync(Live live, AgentEvent e, string? redactedErrorMessage, JsonNode? redactedStructured, TurnTelemetry? telemetry)
    {
        var isOk = string.Equals(telemetry?.OutcomeStatus, "ok", StringComparison.Ordinal) && e.IsError != true;
        var assistantText = ExtractTurnAssistantText(live, e, isOk);
        var workflowStep = isOk ? live.WorkflowStep : null;

        // Persisted (outbox) so the workflow engine gets the step result even if it is busy or the app restarts.
        await db.WriteAsync((c, tx) => EventStore.AppendAsync(c, tx, EventEnvelope.Create(SessionEventTypes.TurnCompleted, new
        {
            sessionId = live.Id,
            status = e.Status,
            isError = e.IsError == true,
            code = e.Code,
            message = redactedErrorMessage,
            structured = redactedStructured,
            assistantText,
            workflowStep,
            startedAtMs = telemetry?.StartedAtMs,
            firstTokenAtMs = telemetry?.FirstTokenAtMs,
            endedAtMs = telemetry?.EndedAtMs,
            durationApiMs = telemetry?.DurationApiMs,
            modelMs = telemetry?.ModelMs,
            toolMs = telemetry?.ToolMs,
            toolCalls = telemetry?.ToolCalls,
            outcomeStatus = telemetry?.OutcomeStatus,
            errorCode = telemetry?.ErrorCode,
            model = telemetry?.Model,
        }, live.ProjectId, live.TicketId, live.Id, at: time.GetUtcNow()))).ConfigureAwait(false);
        outbox.Notify();
    }

    private string? ExtractTurnAssistantText(Live live, AgentEvent e, bool isOk)
    {
        var hasCaptured = _lastAssistantText.TryGetValue(live, out var captured);
        _lastAssistantText.Remove(live);
        if (!isOk)
        {
            return null;
        }

        var raw = hasCaptured && !string.IsNullOrWhiteSpace(captured)
            ? captured
            : !string.IsNullOrWhiteSpace(e.Text) ? e.Text : null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var redacted = redactor.Redact(raw).Trim();
        if (redacted.Length == 0)
        {
            return null;
        }

        return redacted.Length <= TurnAssistantTextLimit
            ? redacted
            : redacted[..TurnAssistantTextLimit].TrimEnd();
    }

    internal static string StopDetailFor(ProviderKind kind, string code)
    {
        if (kind == ProviderKind.GeminiCli)
        {
            return code switch
            {
                "auth_expired" => "Gemini CLI sign-in expired. Re-authenticate using the official gemini CLI in your terminal inside KanbanShift's isolated provider home (GEMINI_CLI_HOME), then click Retry.",
                "rate_limited" => "The provider's usage limit was reached. KanbanShift does not retry on its own: wait for the limit to reset, then click Retry.",
                _ => "The provider refused requests from this account. Check the provider's usage policy; KanbanShift does not switch billing or retry automatically.",
            };
        }

        return code switch
        {
            "auth_expired" => "The provider sign-in expired. Sign in again from Settings → Providers, then click Retry.",
            "rate_limited" => "The provider's usage limit was reached. KanbanShift does not retry on its own: wait for the limit to reset and click Retry, "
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
            live.WaitingForLease = false;
            await SetLiveStatusAsync(live, SessionStatus.Idle, "approval_mode_failed",
                "Could not apply the requested approval mode; queued turns were held back.", ct).ConfigureAwait(false);
            await ReleaseIdleChatLeaseAsync(live).ConfigureAwait(false);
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
            live.WaitingForLease = false;
            await SetLiveStatusAsync(live, SessionStatus.Idle, null, null, ct).ConfigureAwait(false);
            await ReleaseIdleChatLeaseAsync(live).ConfigureAwait(false);
            ArmIdleTimer(live);
            return;
        }

        if (live.NeedsRestartForSettings)
        {
            live.StopStatus = SessionStatus.Completed;
            live.StopCode = "settings_restart";
            live.NeedsRestartForSettings = false;
            live.RequeueOnFinish = true;
            _ = Task.Run(() => DisposeAgentAsync(live), CancellationToken.None);
            return;
        }

        // Re-acquire the workspace writer lease when an Idle standalone Write Chat session starts a new turn.
        if (live.Mode == AgentMode.Write && !live.HoldsWorkspaceLease)
        {
            var conflict = await leases.TryAcquireAsync(live.Workspace, "session", live.Id, live.TicketId, ct).ConfigureAwait(false);
            if (conflict is not null)
            {
                live.IdleTimer?.Dispose();
                var leaseDetail = WorkspaceLeaseHolders.IsTerminal(conflict)
                    ? "Terminal open · workflow paused"
                    : "Waiting for the workspace: another run is writing in it.";
                var shouldAnnounce = !live.WaitingForLease || live.Status != SessionStatus.Queued;
                live.WaitingForLease = true;
                if (shouldAnnounce)
                {
                    await SetLiveStatusAsync(live, SessionStatus.Queued, SessionQueueCodes.WorkspaceBusy, leaseDetail, ct).ConfigureAwait(false);
                }

                return;
            }

            live.WaitingForLease = false;
            live.HoldsWorkspaceLease = true;
        }

        live.IdleTimer?.Dispose();
        live.TurnActive = true;
        live.LastDispatchedMessageId = next.Id;
        live.ResetTurnTelemetry(Now());
        _lastAssistantText.Remove(live);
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

    /// <summary>
    /// Releases <c>workspace_leases</c> immediately when a standalone Write Chat session (<c>WorkflowStep == null</c>)
    /// becomes Idle so it never blocks terminals or workflow steps while waiting for the user's next prompt.
    /// </summary>
    private async Task ReleaseIdleChatLeaseAsync(Live live)
    {
        if (live.Mode != AgentMode.Write || live.WorkflowStep is not null || !live.HoldsWorkspaceLease)
        {
            return;
        }

        live.HoldsWorkspaceLease = false;
        await leases.ReleaseAsync(live.Id).ConfigureAwait(false);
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
            live.StopDetail = "Stopped after being idle. Click Retry or open in a terminal to continue.";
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
