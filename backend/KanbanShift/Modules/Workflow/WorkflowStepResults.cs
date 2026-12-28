using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Automation.Contracts;
using KanbanShift.Modules.FormalVerification.Contracts;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Memory.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.Team;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow;

internal sealed partial class WorkflowEngine
{
    // ================================================================ session results (outbox)

    internal const string SignedInRetryDetail = "You're signed in again. Retry to continue this step.";

    public bool CanHandle(string eventType) =>
        eventType is SessionEventTypes.TurnCompleted
            or SessionEventTypes.Changed
            or TicketEvents.VersionCreated
            or TicketEvents.Removed
            or ProviderEvents.Changed
            or FormalVerificationEvents.Changed;

    public async Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        if (envelope.Type == FormalVerificationEvents.Changed)
        {
            if (envelope.TicketId is { } checkedTicketId)
            {
                Track(Task.Run(() => CheckFormalAsync(checkedTicketId), CancellationToken.None));
            }

            return;
        }

        if (envelope.Type == ProviderEvents.Changed)
        {
            await OnProviderChangedAsync(envelope, ct).ConfigureAwait(false);
            return;
        }

        if (envelope.Type == TicketEvents.Removed)
        {
            if (envelope.TicketId is { } removedTicketId)
            {
                await RetireTicketAsync(removedTicketId, repoLockHeld: false, ct).ConfigureAwait(false);
            }

            return;
        }

        if (envelope.Type == TicketEvents.VersionCreated)
        {
            await OnTicketVersionAsync(envelope, ct).ConfigureAwait(false);
            return;
        }

        if (envelope.SessionId is not { } sessionId)
        {
            return;
        }

        // D45: the side chat is no step and no chat turn of the workflow, so it proves nothing about a new Lead either.
        if (await IsLeadChatAsync(sessionId, ct).ConfigureAwait(false))
        {
            return;
        }

        // D38: before FindRunAsync, which waits while a running step has no session. That is normal for a team, and would hold up every event.
        if (await HandleTeamSessionAsync(sessionId, envelope, ct).ConfigureAwait(false))
        {
            return;
        }

        var p = envelope.Payload;
        if (envelope.Type == SessionEventTypes.Changed)
        {
            var status = StringProp(p, "status");
            var queueCode = StringProp(p, "code");
            var queueDetail = StringProp(p, "detail");
            if ((status == "queued" && SessionWaiting(queueCode, queueDetail) is not null) || status is "starting" or "running")
            {
                var waitingRun = await FindRunAsync(sessionId, envelope.TicketId, wait: status == "queued", ct).ConfigureAwait(false);
                if (waitingRun is { Status: "running" } && envelope.At >= waitingRun.Started_At)
                {
                    var reason = status == "queued" ? SessionWaiting(queueCode, queueDetail) : null;
                    if (reason is null)
                    {
                        StartTriageClock(waitingRun.Ticket_Id, sessionId);
                    }

                    await SetWaitingAsync(waitingRun.Ticket_Id, (int)waitingRun.Revision, reason?.Waiting, reason?.Detail).ConfigureAwait(false);
                }

                return;
            }

            if (status is "failed" or "cancelled" or "interrupted" or "completed")
            {
                var run = await FindRunAsync(sessionId, envelope.TicketId, wait: true, ct).ConfigureAwait(false);
                if (run is null && status == "failed" && envelope.TicketId is { } chatTicketId)
                {
                    await OnChatTurnAsync(chatTicketId, sessionId, ok: false, StringProp(p, "detail"), ct).ConfigureAwait(false);
                }

                // A resumed session (D24/B08) ended its earlier run before this one started: ignore stale end events
                // when the session has already been requeued or is active again.
                var belongsToRun = run is not null && (status == "completed" ? envelope.At > run.Started_At : envelope.At >= run.Started_At);
                if (run is { Status: "running" } && belongsToRun)
                {
                    var currentSession = await sessions.GetAsync(sessionId, ct).ConfigureAwait(false);
                    if (currentSession is { Status: SessionStatus.Queued or SessionStatus.Starting or SessionStatus.Running or SessionStatus.AwaitingApproval or SessionStatus.Idle })
                    {
                        return;
                    }

                    if (run.Step == "testing")
                    {
                        FinishTriage(run.Ticket_Id, sessionId, null, "The AI stopped before it found the cause.");
                        return;
                    }

                    var failedCode = status == "failed" ? StringProp(p, "code") : null;
                    var failedDetail = StringProp(p, "detail");
                    var outcome = status == "failed"
                        ? failedCode == "auth_expired"
                            ? new StepOutcome(OutcomeKind.Failed, WorkflowReasons.AuthExpired,
                                failedDetail ?? "The provider sign-in expired. Sign in again from Settings → Providers, then click Retry.")
                            : new StepOutcome(OutcomeKind.Failed, WorkflowReasons.ProviderUnavailable,
                                failedDetail ?? failedCode ?? "The agent session failed.")
                        : status == "interrupted" && StringProp(p, "code") == SessionStopCodes.PausedForChat
                            ? PausedOutcome
                            : new StepOutcome(OutcomeKind.Interrupted, WorkflowReasons.Cancelled, "The agent session ended before the step finished.");

                    // Re-check the sign-in before closing the run, and retry in-place (staying Running) on a transient auth flake
                    // so Activity and the UI never flash Blocked twice.
                    var retrySignIn = failedCode == "auth_expired"
                                      && await ShouldAutoRetryAfterAuthFailureAsync(sessionId, run.Ticket_Id, (int)run.Revision, ColumnOf(run.Step), failedDetail)
                                          .ConfigureAwait(false);
                    if (retrySignIn)
                    {
                        outcome = new StepOutcome(OutcomeKind.AuthRetry, WorkflowReasons.AuthExpired, outcome.Detail);
                    }
                    else if (status == "failed" && run.Step != "codeReview"
                        && await UndoSwitchAsync(run.Ticket_Id, sessionId, outcome.Detail, run.Agent).ConfigureAwait(false) is { } undone)
                    {
                        outcome = outcome with { Detail = undone };
                    }

                    await CompleteAsync(run.Ticket_Id, ColumnOf(run.Step), (int)run.Revision, run.Id, outcome).ConfigureAwait(false);
                }
            }

            return;
        }

        var turnStatus = StringProp(p, "status");
        var isError = p.TryGetProperty("isError", out var ie) && ie.ValueKind == JsonValueKind.True;
        var stepRun = await FindRunAsync(sessionId, envelope.TicketId, wait: true, ct).ConfigureAwait(false);
        if (stepRun is null && envelope.TicketId is { } chatTicket && turnStatus != "interrupted")
        {
            await OnChatTurnAsync(chatTicket, sessionId, !isError && turnStatus is "completed" or "success" or null, StringProp(p, "message"), ct)
                .ConfigureAwait(false);
        }

        if (stepRun is not { Status: "running" })
        {
            return;
        }

        var step = ColumnOf(stepRun.Step);
        if (step == Column.Testing)
        {
            // D35: the answer of the classification agent. The engine that asked waits for it and completes the step.
            var ok = !isError && turnStatus is "completed" or "success" or null;
            var answer = ok && p.TryGetProperty("structured", out var cause) && cause.ValueKind == JsonValueKind.Object ? JsonNode.Parse(cause.GetRawText()) : null;
            FinishTriage(stepRun.Ticket_Id, sessionId, answer, ok ? null : "The AI could not finish.");
            await EndSessionQuietlyAsync(sessionId, SessionStatus.Completed, "step_completed").ConfigureAwait(false);
            return;
        }

        StepOutcome result;
        Learning[] learnings = [];
        string? failureCode = null;
        string? failureMessage = null;
        var turnOk = false;
        if (turnStatus == "interrupted")
        {
            result = new StepOutcome(OutcomeKind.Interrupted, WorkflowReasons.Cancelled, "The step was interrupted.");
        }
        else if (isError || turnStatus is not ("completed" or "success" or null))
        {
            var code = StringProp(p, "code");
            failureCode = code;
            var message = StringProp(p, "message");
            failureMessage = message;
            result = AgentFailure(code, message);
        }
        else
        {
            var structured = p.TryGetProperty("structured", out var st) && st.ValueKind == JsonValueKind.Object ? JsonNode.Parse(st.GetRawText()) : null;
            turnOk = true;
            result = await JudgeAsync(stepRun, step, structured).ConfigureAwait(false);
            if (structured?["learnings"] is JsonArray items)
            {
                learnings = ReadLearnings(items);
            }
        }

        // Re-check the sign-in before closing the run, and retry in-place (staying Running) on a transient auth flake
        // so Activity and the UI never flash Blocked twice.
        var retryAuth = false;
        if (failureCode == "auth_expired")
        {
            retryAuth = await ShouldAutoRetryAfterAuthFailureAsync(sessionId, stepRun.Ticket_Id, (int)stepRun.Revision, step, failureMessage)
                .ConfigureAwait(false);
            if (retryAuth)
            {
                result = new StepOutcome(OutcomeKind.AuthRetry, WorkflowReasons.AuthExpired, result.Detail);
            }
        }
        else
        {
            ResetAuthRetries(stepRun.Ticket_Id, (int)stepRun.Revision, step);
        }

        // D39: a new model or provider counts only after its first turn worked.
        if (step != Column.CodeReview)
        {
            if (turnOk)
            {
                await ConfirmSwitchAsync(stepRun.Ticket_Id, sessionId, stepRun.Agent).ConfigureAwait(false);
            }
            else if (turnStatus != "interrupted" && !retryAuth
                     && await UndoSwitchAsync(stepRun.Ticket_Id, sessionId, result.Detail, stepRun.Agent).ConfigureAwait(false) is { } undone)
            {
                result = result with { Detail = undone };
            }
        }

        // End the step's session first: the next step starts a new session on the same ticket (one active session per ticket, D17).
        // Its SessionChanged(completed) is handled after this event, when the run is already closed.
        await EndSessionQuietlyAsync(sessionId, SessionStatus.Completed, "step_completed").ConfigureAwait(false);
        await CompleteAsync(stepRun.Ticket_Id, step, (int)stepRun.Revision, stepRun.Id, result, learnings, (int)stepRun.Ticket_Version).ConfigureAwait(false);
    }

    /// <summary>What a failed turn means for its step, and what the user can do.</summary>
    internal static StepOutcome AgentFailure(string? code, string? message) => code switch
    {
        "auth_expired" => new StepOutcome(OutcomeKind.Failed, WorkflowReasons.AuthExpired,
            message ?? "The provider sign-in expired. Sign in again from Settings → Providers, then click Retry."),
        "rate_limited" => new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.RateLimited,
            "The provider's usage limit was reached. Retry the step after the limit resets (it is not retried automatically)."),
        "provider_policy" => new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.ProviderPolicy,
            "The provider refused requests from this account. Check its usage policy; to continue on API billing, choose an "
            + "API key profile in Settings → Providers and retry."),
        _ => new StepOutcome(OutcomeKind.Failed, WorkflowReasons.StepFailed, message ?? "The agent reported an error."),
    };

    internal Learning[] ReadLearnings(JsonArray items)
    {
        var result = new List<Learning>();
        foreach (var item in items.Take(5))
        {
            try
            {
                if (item?.Deserialize<Learning>(EventEnvelope.Json) is
                    {
                        Content.Length: > 0 and <= 2000, Type.Length: > 0 and <= 60,
                        Evidence.Length: > 0 and <= 1000, Files.Count: <= 20
                    } l && l.Files.All(f => f is { Length: <= 300 })
                    && !string.IsNullOrWhiteSpace(l.Content) && !string.IsNullOrWhiteSpace(l.Evidence))
                {
                    result.Add(new Learning(redactor.Redact(l.Type), redactor.Redact(l.Content), redactor.Redact(l.Evidence),
                        [.. l.Files.Select(redactor.Redact)]));
                }
            }
            catch (JsonException)
            {
                // Ignore malformed optional suggestions without invalidating the step.
            }
        }

        return result.ToArray();
    }

    /// <summary>
    /// B07/Q4: when a provider becomes signed in again, update any ticket blocked on <see cref="WorkflowReasons.AuthExpired"/>
    /// for that provider to surface an actionable retry prompt without auto-starting the step.
    /// </summary>
    private async Task OnProviderChangedAsync(EventEnvelope envelope, CancellationToken ct)
    {
        var kind = KindOf(StringProp(envelope.Payload, "kind"));
        if (kind is null)
        {
            return;
        }

        IReadOnlyList<ProviderStatusDto> all;
        try
        {
            all = await providerRegistry.ListAsync(ct).ConfigureAwait(false);
        }
        catch (ProviderException)
        {
            return;
        }

        var provider = all.FirstOrDefault(p => p.Kind == kind.Value);
        if (provider is null || provider.Auth.State != AuthState.LoggedIn)
        {
            return;
        }

        List<Row> blockedRows;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            blockedRows = [.. await c.QueryAsync<Row>(new CommandDefinition(
                $"SELECT {Columns} FROM ticket_workflow WHERE substate = 'blocked' AND reason = @reason",
                new
                {
                    reason = WorkflowReasons.AuthExpired,
                }, cancellationToken: ct)).ConfigureAwait(false)];
        }

        foreach (var row in blockedRows)
        {
            var col = ColumnOf(row.Col);
            if (StepAgent(row, col)?.Provider != kind.Value)
            {
                continue;
            }

            using var ticketLockReference = _locks.Rent(row.Ticket_Id);
            var ticketLock = ticketLockReference.Value;
            await ticketLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var updated = await db.WriteAsync(async (c, tx) =>
                {
                    var current = await c.QueryFirstOrDefaultAsync<Row>(new CommandDefinition(
                        $"SELECT {Columns} FROM ticket_workflow WHERE ticket_id = @ticketId",
                        new
                        {
                            ticketId = row.Ticket_Id,
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                    if (current is null
                        || current.Substate != "blocked"
                        || current.Reason != WorkflowReasons.AuthExpired
                        || string.Equals(current.Detail, SignedInRetryDetail, StringComparison.Ordinal))
                    {
                        return false;
                    }

                    var now = Now();
                    await c.ExecuteAsync(new CommandDefinition(
                        "UPDATE ticket_workflow SET detail = @detail, updated_at = @now WHERE ticket_id = @ticketId",
                        new
                        {
                            ticketId = current.Ticket_Id,
                            detail = SignedInRetryDetail,
                            now,
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                    await EventStore.AppendAsync(c, tx, EventEnvelope.Create(WorkflowEvents.Changed, new
                    {
                        ticketId = current.Ticket_Id,
                        column = current.Col,
                        substate = current.Substate,
                        reason = current.Reason,
                        detail = SignedInRetryDetail,
                        revision = (int)current.Revision,
                    }, current.Project_Id, current.Ticket_Id, at: time.GetUtcNow()), ct).ConfigureAwait(false);
                    return true;
                }, ct).ConfigureAwait(false);

                if (updated)
                {
                    ResetAuthRetries(row.Ticket_Id, (int)row.Revision, col);
                    outbox.Notify();
                }
            }
            finally
            {
                ticketLock.Release();
            }
        }
    }

    private async Task OnTicketVersionAsync(EventEnvelope envelope, CancellationToken ct)
    {
        if (envelope.TicketId is not { } ticketId || !envelope.Payload.TryGetProperty("version", out var v) || !v.TryGetInt32(out var version))
        {
            return;
        }

        if (await ReadRowAsync(ticketId, ct).ConfigureAwait(false) is null)
        {
            return; // Not in the workflow yet: Start will use the current version.
        }

        try
        {
            await ExecuteAsync(ticketId, new TicketChangedCommand(version), "ticketChanged", "system", null, ct).ConfigureAwait(false);
        }
        catch (WorkflowException ex)
        {
            log.LogDebug("Ticket change of {Ticket} not applied: {Code}", ticketId, ex.Code);
        }
    }

    /// <summary>
    /// Finds the step run linked to <paramref name="sessionId"/>. Only waits when <paramref name="ticketId"/> has an
    /// unlinked running step run (<c>session_id IS NULL</c>), so standalone Ask chat sessions return immediately without
    /// stalling the serial outbox dispatcher.
    /// </summary>
    private async Task<StepRow?> FindRunAsync(string sessionId, string? ticketId, bool wait, CancellationToken ct)
    {
        for (var i = 0; i < (wait ? 30 : 1); i++)
        {
            var pendingLink = false;
            await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
            {
                var run = await c.QueryFirstOrDefaultAsync<StepRow>(new CommandDefinition(
                    $"SELECT {StepColumns} FROM step_runs WHERE session_id = @sessionId ORDER BY started_at DESC, rowid DESC LIMIT 1",
                    new
                    {
                        sessionId,
                    }, cancellationToken: ct)).ConfigureAwait(false);
                if (run is not null)
                {
                    return run;
                }

                if (wait && ticketId is not null)
                {
                    pendingLink = await c.ExecuteScalarAsync<bool>(new CommandDefinition(
                        "SELECT EXISTS(SELECT 1 FROM step_runs WHERE ticket_id = @ticketId AND status = 'running' AND session_id IS NULL AND phase IS NULL)",
                        new
                        {
                            ticketId,
                        }, cancellationToken: ct)).ConfigureAwait(false);
                }
            }

            if (!pendingLink)
            {
                return null;
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>Validates the structured output, stores the artifact and evaluates the gate.</summary>
    private async Task<StepOutcome> JudgeAsync(StepRow run, Column step, JsonNode? output)
    {
        switch (step)
        {
            case Column.Explain:
                {
                    var (explain, error) = StepContracts.ParseExplain(output);
                    if (explain is null)
                    {
                        return new StepOutcome(OutcomeKind.Invalid, WorkflowReasons.InvalidStructuredOutput, error);
                    }

                    // D16: persist Explain summary and open questions as a SQLite artifact regardless of AC presence.
                    // Hypothesized criteria from Explain are stored only as non-approved notes, never silently marked confirmed.
                    var questions = explain.Questions.Select(q => q.Trim()).Where(q => q.Length > 0).Take(50).ToList();
                    var notes = explain.AcceptanceCriteria.Take(50).ToList();
                    await SaveExplainAsync(run, explain.Summary, questions, notes).ConfigureAwait(false);
                    await SaveHandoffAsync(run, output).ConfigureAwait(false);
                    return new StepOutcome(OutcomeKind.Passed, null, explain.Summary);
                }

            case Column.Plan:
                {
                    var plan = StepContracts.ParsePlan(output);
                    if (plan is null)
                    {
                        return new StepOutcome(OutcomeKind.Invalid, WorkflowReasons.InvalidStructuredOutput, "The plan did not match the schema.");
                    }

                    return await JudgePlanAsync(run, plan, output).ConfigureAwait(false);
                }

            case Column.CodeReview:
                return await JudgeReviewAsync(run, step, output).ConfigureAwait(false);
            case Column.Implement:
                {
                    var implement = StepContracts.ParseImplement(output);
                    if (implement is null)
                    {
                        return new StepOutcome(OutcomeKind.Invalid, WorkflowReasons.InvalidStructuredOutput, "The Implement answer did not match the schema.");
                    }

                    if (run.Phase is not null && ImplementTeam is { } team
                        && (await ReadRowAsync(run.Ticket_Id, default).ConfigureAwait(false))?.Workspace_Path is { } folder
                        && await team.FinishProblemAsync(folder, run.TeamState).ConfigureAwait(false) is { } unfinished)
                    {
                        return new StepOutcome(OutcomeKind.Invalid, WorkflowReasons.InvalidStructuredOutput, unfinished);
                    }

                    if (await CheckResponsesAsync(run, output).ConfigureAwait(false) is { } invalid)
                    {
                        return invalid;
                    }

                    await SaveHandoffAsync(run, output).ConfigureAwait(false);
                    return new StepOutcome(OutcomeKind.Passed, null, implement.Summary);
                }
            default:
                return new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.StepFailed, "Unexpected step.");
        }
    }

    /// <summary>D11 dialogue: a producer must answer every open blocker/major finding. Stores the answers; returns an Invalid outcome when it did not.</summary>
    private async Task<StepOutcome?> CheckResponsesAsync(StepRow run, JsonNode? output)
    {
        var responses = ReviewDialogue.ParseResponses(output);
        if (responses is null)
        {
            return new StepOutcome(OutcomeKind.Invalid, WorkflowReasons.InvalidStructuredOutput, "findingResponses did not match the schema.");
        }

        var missing = ReviewDialogue.MissingResponses(run.OpenFindings, responses);
        if (missing.Count > 0)
        {
            return new StepOutcome(OutcomeKind.Invalid, WorkflowReasons.InvalidStructuredOutput,
                $"Answer every blocker and major finding in findingResponses (fixed or wont_fix with the reason). Missing: {string.Join(", ", missing)}.");
        }

        await SaveResponsesAsync(run.Id, responses).ConfigureAwait(false);
        return null;
    }

    private Task<int> SaveExplainAsync(StepRow run, string summary, IReadOnlyList<string> questions, IReadOnlyList<string> notes) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO explain_results(id, step_run_id, ticket_id, ticket_version, revision, summary, questions_json, notes_json, created_at)
            VALUES (@id, @run, @ticketId, @ticketVersion, @revision, @summary, @questions, @notes, @now)
            """, new
            {
                id = Ulid.NewUlid(time.GetUtcNow()),
                run = run.Id,
                ticketId = run.Ticket_Id,
                ticketVersion = run.Ticket_Version,
                revision = run.Revision,
                summary,
                questions = StepContracts.Json(questions),
                notes = StepContracts.Json(notes),
                now = Now(),
            }, tx)));

    /// <summary>The version of the stored plan, or null when the run was stopped in the meantime.</summary>
    private async Task<int?> SavePlanAsync(StepRow run, StepContracts.PlanOutput plan)
    {
        var hash = StepContracts.Hash(plan.Markdown + "\n" + StepContracts.Json(plan.AcMapping));
        return await db.WriteAsync<int?>(async (c, tx) =>
        {
            // Storing a plan deletes the older ones, so a run that was stopped in the meantime must not store its plan.
            var isRunning = await c.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS(SELECT 1 FROM step_runs WHERE id = @id AND status = 'running')", new
                {
                    id = run.Id,
                }, tx)).ConfigureAwait(false);
            if (!isRunning)
            {
                return null;
            }

            var version = await c.ExecuteScalarAsync<long>(new CommandDefinition("SELECT COALESCE(MAX(version), 0) FROM plans WHERE ticket_id = @ticketId",
                new
                {
                    ticketId = run.Ticket_Id,
                }, tx)).ConfigureAwait(false) + 1;
            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO plans(id, ticket_id, ticket_version, version, markdown, ac_mapping_json, hash, status, created_by, step_run_id, created_at)
                VALUES (@id, @ticketId, @ticketVersion, @version, @markdown, @mapping, @hash, 'draft', 'agent', @run, @now)
                """, new
                {
                    id = Ulid.NewUlid(time.GetUtcNow()),
                    ticketId = run.Ticket_Id,
                    ticketVersion = run.Ticket_Version,
                    version,
                    markdown = plan.Markdown,
                    mapping = StepContracts.Json(plan.AcMapping),
                    hash,
                    run = run.Id,
                    now = Now(),
                }, tx)).ConfigureAwait(false);
            await DeleteOlderPlansAsync(c, tx, run.Ticket_Id, version).ConfigureAwait(false);
            return (int)version;
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// D11: the host checks the plan and keeps the result as a plan check, next to the reviews. Questions of the Lead wait for the user; without
    /// them the plan is complete, and the user approves it.
    /// </summary>
    private async Task<StepOutcome> JudgePlanAsync(StepRow run, StepContracts.PlanOutput plan, JsonNode? output)
    {
        var ac = await ReadAcAsync(run.Ticket_Id, confirmedOnly: true, ticketVersion: (int)run.Ticket_Version).ConfigureAwait(false);
        if (StepContracts.PlanProblems(plan, ac?.Items ?? []) is { Count: > 0 } problems)
        {
            return new StepOutcome(OutcomeKind.Invalid, WorkflowReasons.InvalidStructuredOutput, "The plan is not complete. " + string.Join(" ", problems));
        }

        if (await CheckResponsesAsync(run, output).ConfigureAwait(false) is { } invalid)
        {
            return invalid;
        }

        if (await SavePlanAsync(run, plan).ConfigureAwait(false) is not { } version)
        {
            return new StepOutcome(OutcomeKind.Interrupted, WorkflowReasons.Cancelled, "The step was stopped.");
        }

        await SaveHandoffAsync(run, output).ConfigureAwait(false);
        var last = await LastFindingNumberAsync(run.Ticket_Id).ConfigureAwait(false);
        var questions = plan.Questions.Select((q, i) => q with { Id = $"F-{last + i + 1}" }).ToList();
        var row = await ReadRowAsync(run.Ticket_Id, default).ConfigureAwait(false);
        var fingerprint = row?.Workspace_Path is { } path ? await TryFingerprintAsync(path).ConfigureAwait(false) : null;

        // A question is stored like one of a review, so ids, answers and the dialogue work in the same way.
        var asked = questions.Select(q => new ReviewFindingDto(q.Id, "question", null, null, q.Text, q.Rationale ?? "")).ToList();
        var check = new StepContracts.ReviewOutput(questions.Count == 0 ? "approved" : "changes_requested", "", asked, []);
        await SaveReviewAsync(run with { Plan_Version = version }, "plan", check, questions.Count == 0 ? "passed" : "rejected", [], null, fingerprint,
            questions: questions).ConfigureAwait(false);
        if (questions.Count > 0)
        {
            return new StepOutcome(OutcomeKind.NeedsAnswer, WorkflowReasons.ReviewQuestion,
                "The plan needs your answer: " + string.Join(" ", questions.Select(q => $"{q.Id}: {q.Text}")));
        }

        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            UPDATE plans SET status = 'approved', approved_at = @now
            WHERE ticket_id = @ticketId AND version = @version AND status = 'draft'
                AND EXISTS(SELECT 1 FROM step_runs WHERE id = @runId AND status = 'running')
            """, new
            {
                ticketId = run.Ticket_Id,
                version,
                runId = run.Id,
                now = Now(),
            }, tx))).ConfigureAwait(false);
        return new StepOutcome(OutcomeKind.Passed);
    }

    private async Task<StepOutcome> JudgeReviewAsync(StepRow run, Column step, JsonNode? output)
    {
        var review = StepContracts.ParseReview(output);
        var recheck = run.OpenFindings;
        var followups = ReviewDialogue.ParseFollowups(output, recheck);
        string invalidReason = "The review did not match the schema.";
        if (review is not null && run.Phase == TeamPhases.Combine && ReviewTeam is { } team)
        {
            (review, var missing) = await team.MergeAsync(run, review!, output).ConfigureAwait(false);
            invalidReason = missing ?? invalidReason;
        }

        if (review is not null && followups is not null)
        {
            review = review with { Findings = ReviewDialogue.Renumber(review.Findings, await LastFindingNumberAsync(run.Ticket_Id).ConfigureAwait(false)) };
        }
        else
        {
            review = null;
        }

        var row = await ReadRowAsync(run.Ticket_Id, default).ConfigureAwait(false);
        var fingerprintEnd = row?.Workspace_Path is { } path ? await TryFingerprintAsync(path).ConfigureAwait(false) : null;
        const string kind = "code";
        if (review is null)
        {
            await SaveReviewAsync(run, kind, null, "invalid", [], output, fingerprintEnd).ConfigureAwait(false);
            return new StepOutcome(OutcomeKind.Invalid, WorkflowReasons.InvalidStructuredOutput, invalidReason);
        }

        var ticketForReview = await tickets.GetAsync(run.Ticket_Id).ConfigureAwait(false);
        var skipped = row?.State.Skipped ?? SkippedSteps.None;
        var allowZeroAc = AllowsZeroAc(ticketForReview) || skipped.Has(SkippedSteps.Explain);
        var ac = await ReadAcAsync(run.Ticket_Id, confirmedOnly: true, ticketVersion: (int)run.Ticket_Version).ConfigureAwait(false);
        var problems = StepContracts.ReviewGate(review, ac?.Items ?? [], allowZeroAc);
        problems.AddRange(ReviewDialogue.RecheckProblems(recheck, followups!));
        var questions = ReviewDialogue.Questions(review.Findings, recheck, followups!, review.Questions);

        // D11: the review only counts if nothing changed while it ran and it reviewed the current plan / ticket version.
        if (run.Fingerprint_Start is null || fingerprintEnd is null || run.Fingerprint_Start != fingerprintEnd)
        {
            await SaveReviewAsync(run, kind, review, "invalid", ["The workspace changed while the review ran."], output, fingerprintEnd)
                .ConfigureAwait(false);
            return new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.ReviewInvalid, "The workspace changed while the review ran. Retry the review.");
        }

        // D11/D27 final gate: the review counts only on top of matching test evidence. Missing or old evidence is not a code
        // defect: block (Run tests / Retry), never loop back to Implement.
        if (step == Column.CodeReview && row is not null && !skipped.Has(SkippedSteps.Testing)
                                      && await TestEvidenceProblemAsync(run, row.Project_Id, fingerprintEnd).ConfigureAwait(false) is { } evidence)
        {
            await SaveReviewAsync(run, kind, review, "stale", [evidence], output, fingerprintEnd).ConfigureAwait(false);
            return new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.TestEvidenceStale, evidence + " Run the tests again.");
        }

        if (step == Column.CodeReview)
        {
            var ticket = ticketForReview;
            var currentPlan = await ReadPlanAsync(run.Ticket_Id, null).ConfigureAwait(false);
            string? gateProblem = null;
            if (ticket is null || ticket.Version != run.Ticket_Version)
            {
                gateProblem = "The ticket version changed since the code review started.";
            }
            else if (!allowZeroAc && (ac is null || ac.Items.Count == 0 || ac.TicketVersion != ticket.Version))
            {
                gateProblem = "Confirmed acceptance criteria are required before Done.";
            }
            else if (!skipped.Has(SkippedSteps.Plan)
                     && (currentPlan is not { Status: "approved" } || currentPlan.TicketVersion != ticket.Version || currentPlan.Version != run.Plan_Version))
            {
                gateProblem = "An approved plan for the current ticket version is required before Done.";
            }

            if (gateProblem is not null)
            {
                await SaveReviewAsync(run, kind, review, "stale", [gateProblem], output, fingerprintEnd).ConfigureAwait(false);
                return new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.ReviewInvalid, gateProblem);
            }
        }

        if (questions.Count > 0)
        {
            // Only the user can settle these: wait for the answers instead of spending a retry loop on a guess.
            await SaveReviewAsync(run, kind, review, "rejected", problems, output, fingerprintEnd, followups, questions).ConfigureAwait(false);
            return new StepOutcome(OutcomeKind.NeedsAnswer, WorkflowReasons.ReviewQuestion,
                "The review needs your answer: " + string.Join(" ", questions.Select(q => $"{q.Id}: {q.Text}")));
        }

        var passed = problems.Count == 0;
        await SaveReviewAsync(run, kind, review, passed ? "passed" : "rejected", problems, output, fingerprintEnd, followups).ConfigureAwait(false);
        return passed ? new StepOutcome(OutcomeKind.Passed, null, review.Summary)
            : new StepOutcome(OutcomeKind.Rejected, "changesRequested", StepContracts.Feedback(review.Summary, problems));
    }

    private async Task SaveReviewAsync(StepRow run, string kind, StepContracts.ReviewOutput? review, string effective, IReadOnlyList<string> problems,
        JsonNode? raw, string? fingerprintEnd, IReadOnlyList<FindingFollowupDto>? followups = null, IReadOnlyList<ReviewQuestionDto>? questions = null)
    {
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO review_results(id, step_run_id, ticket_id, kind, revision, ticket_version, plan_version, fingerprint_start, fingerprint_end,
                ai_verdict, effective, summary, findings_json, ac_json, gate_problems_json, raw_json, followups_json, questions_json, created_at)
            VALUES (@id, @run, @ticketId, @kind, @revision, @ticketVersion, @planVersion, @fpStart, @fpEnd, @verdict, @effective, @summary,
                @findings, @ac, @problems, @raw, @followups, @questions, @now)
            """, new
            {
                id = Ulid.NewUlid(time.GetUtcNow()),
                run = run.Id,
                ticketId = run.Ticket_Id,
                kind,
                revision = run.Revision,
                ticketVersion = run.Ticket_Version,
                planVersion = run.Plan_Version,
                fpStart = run.Fingerprint_Start,
                fpEnd = fingerprintEnd,
                verdict = review?.Verdict,
                effective,
                summary = review?.Summary,
                findings = StepContracts.Json(review?.Findings ?? []),
                ac = StepContracts.Json(review?.Ac ?? []),
                problems = StepContracts.Json(problems),
                raw = raw?.ToJsonString(),
                followups = StepContracts.Json(followups ?? []),
                questions = StepContracts.Json(questions ?? []),
                now = Now(),
            }, tx))).ConfigureAwait(false);

        // The other results say nothing about the code as it is now.
        if (review is not null && effective is "passed" or "rejected")
        {
            await ShareFindingsAsync(run.Ticket_Id, review!, followups ?? []).ConfigureAwait(false);
        }
    }

    /// <summary>The findings also become comments of the ticket. They are a copy, so a problem here never changes the review.</summary>
    private async Task ShareFindingsAsync(string ticketId, StepContracts.ReviewOutput review, IReadOnlyList<FindingFollowupDto> followups)
    {
        if (services?.GetService<IReviewNotes>() is not { } notes)
        {
            return;
        }

        try
        {
            var open = review.Findings.Select(f => (f.Id, f.File, f.Line, f.Title, f.Detail))
                .Concat(followups.Where(f => f.Status == "still_open").Select(f => (f.Id, f.File, f.Line, f.Title, f.Detail)))
                .Select(f => new AiReviewNote(f.Id, f.File, f.Line, string.IsNullOrWhiteSpace(f.Detail) ? f.Title : $"{f.Title}\n\n{f.Detail}"))
                .ToList();
            await notes.ImportAsync(ticketId, open, [.. followups.Where(f => f.Status != "still_open").Select(f => f.Id)]).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Could not add the findings of the review of ticket {TicketId} to its comments.", ticketId);
        }
    }

    /// <summary>Closes the step run and feeds the outcome to the state machine (a completion of an old revision or superseded run changes nothing).</summary>
    internal async Task CompleteAsync(string ticketId, Column step, int revision, string? runId, StepOutcome outcome, Learning[]? learnings = null, int version = 0)
    {
        try
        {
            var active = await ReadRowAsync(ticketId, default).ConfigureAwait(false);
            var isCurrentAttempt = false;
            TestProtection? protection = null;
            StepOutcome? proof = null;
            if (active is { Workspace_Path: { } workspace, Substate: "running" } && active.Revision == revision && active.State.Column == step)
            {
                await using (var c = await db.OpenReadAsync().ConfigureAwait(false))
                {
                    var activeRunId = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                        "SELECT id FROM step_runs WHERE ticket_id = @ticketId AND status = 'running' LIMIT 1", new
                        {
                            ticketId,
                        })).ConfigureAwait(false);
                    isCurrentAttempt = runId is null
                        ? activeRunId is null
                        : string.Equals(runId, activeRunId, StringComparison.Ordinal);
                }

                // A paused step did not end, so nothing that follows a step runs.
                if (isCurrentAttempt && outcome.Code != WorkflowReasons.PausedForChat)
                {
                    var context = new AutomationContext(active.Project_Id, ticketId, workspace, active.Col);
                    if (runId is not null)
                    {
                        await automation.FireAsync(step == Column.Testing ? "AfterTesting" : "AfterAgentResponse", context).ConfigureAwait(false);
                    }

                    await automation.FireAsync("AfterStepComplete", context).ConfigureAwait(false);
                    if (step == Column.CodeReview && outcome.Kind == OutcomeKind.Passed)
                    {
                        await using var c = await db.OpenReadAsync().ConfigureAwait(false);
                        var reviewed = await c.ExecuteScalarAsync<string>(
                            "SELECT fingerprint_end FROM review_results WHERE step_run_id=@runId AND effective='passed'", new
                            {
                                runId,
                            }).ConfigureAwait(false);
                        if (reviewed is null || await TryFingerprintAsync(workspace).ConfigureAwait(false) != reviewed)
                        {
                            outcome = new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.TestEvidenceStale, "Files changed after review. Run tests again.");
                        }
                        else
                        {
                            protection = await ReadTestProtectionAsync(active, reviewed).ConfigureAwait(false);
                            proof = await FormalProblemAsync(ticketId).ConfigureAwait(false);
                        }
                    }

                    if (outcome.Kind == OutcomeKind.Rejected && step == Column.CodeReview)
                    {
                        await automation.FireAsync("OnCodeRejected", context).ConfigureAwait(false);
                    }
                    else if (outcome.Kind is OutcomeKind.Blocked or OutcomeKind.Failed or OutcomeKind.Invalid)
                    {
                        await automation.FireAsync("OnError", context).ConfigureAwait(false);
                    }
                }
            }

            var passedBeforeExecute = step == Column.CodeReview && outcome.Kind == OutcomeKind.Passed;
            var needsProof = false;
            var teamSucceeded = false;
            var decision = await ExecuteAsync(ticketId, new StepCompletedCommand(step, revision, outcome, runId), "step:" + ColumnDb(step), "system", null,
                default,
                adjustCommand: async (c, tx, row, cmd) =>
                {
                    if (step != Column.CodeReview || outcome.Kind != OutcomeKind.Passed)
                    {
                        return cmd;
                    }

                    if (row.Revision != revision || row.State.Column != step || row.Substate != "running")
                    {
                        return cmd;
                    }

                    if (runId is not null)
                    {
                        var activeRunId = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                            "SELECT id FROM step_runs WHERE ticket_id = @ticketId AND status = 'running' LIMIT 1", new
                            {
                                ticketId,
                            }, tx)).ConfigureAwait(false);
                        if (!string.Equals(runId, activeRunId, StringComparison.Ordinal))
                        {
                            return cmd;
                        }
                    }

                    var evidence = await FinalCodeReviewEvidenceProblemInTxAsync(c, tx, row, revision, runId).ConfigureAwait(false);
                    var changedTests = evidence is null && !row.State.Skipped.Has(SkippedSteps.Testing)
                        ? await TestProtectionProblemInTxAsync(c, tx, row, protection, protection?.Fingerprint).ConfigureAwait(false)
                        : null;
                    evidence ??= changedTests;
                    if (evidence is null)
                    {
                        if (proof is null)
                        {
                            return cmd;
                        }

                        needsProof = true;
                        outcome = proof;
                        return new StepCompletedCommand(step, revision, outcome, runId);
                    }

                    if (runId is not null)
                    {
                        await c.ExecuteAsync(new CommandDefinition(
                            """
                            UPDATE review_results SET effective = 'stale', gate_problems_json = @problems
                            WHERE step_run_id = @runId AND kind = 'code' AND effective = 'passed'
                            """, new
                            {
                                runId,
                                problems = StepContracts.Json(new[] { evidence }),
                            }, tx)).ConfigureAwait(false);
                    }

                    outcome = changedTests is null
                        ? new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.TestEvidenceStale, evidence + " Run the tests again.")
                        : new StepOutcome(OutcomeKind.NeedsDecision, WorkflowReasons.TestProtection, changedTests);
                    return new StepCompletedCommand(step, revision, outcome, runId);
                },
                afterDecide: async (c, tx, row, _) =>
                {
                    if (runId is null)
                    {
                        return true;
                    }

                    var status = outcome.Kind switch
                    {
                        OutcomeKind.Passed or OutcomeKind.NeedsProof => "succeeded",
                        OutcomeKind.NeedsAcConfirmation => "succeeded",
                        OutcomeKind.NeedsAnswer => "rejected",
                        OutcomeKind.NeedsDecision => "rejected",
                        OutcomeKind.Rejected => "rejected",
                        OutcomeKind.Invalid => "failed",
                        OutcomeKind.AuthRetry => "failed",
                        OutcomeKind.Blocked => "blocked",
                        OutcomeKind.Interrupted => "interrupted",
                        _ => "failed",
                    };
                    var updated = await c.ExecuteAsync(new CommandDefinition(
                        """
                        UPDATE step_runs SET status = @status, outcome_code = @code, outcome_detail = @detail, ended_at = @now
                        WHERE id = @runId AND status = 'running'
                        """, new
                        {
                            runId,
                            status,
                            code = outcome.Code,
                            detail = outcome.Detail,
                            now = Now(),
                        }, tx)).ConfigureAwait(false);
                    if (updated != 1)
                    {
                        return false;
                    }

                    await StepAgents.CloseOrphansAsync(c, tx, ticketId, StepAgentStatus.Cancelled, "The step ended before this agent finished.", Now())
                        .ConfigureAwait(false);
                    teamSucceeded = status == "succeeded" && step == Column.Implement && await c.ExecuteScalarAsync<bool>(new CommandDefinition(
                        "SELECT phase IS NOT NULL FROM step_runs WHERE id = @runId", new
                        {
                            runId,
                        }, tx)).ConfigureAwait(false);
                    if (status == "succeeded" && learnings is { Length: > 0 })
                    {
                        await EventStore.AppendAsync(c, tx, EventEnvelope.Create(MemoryEvents.Proposed, new
                        {
                            runId,
                            version,
                            revision,
                            step = row.Col,
                            items = learnings,
                        }, row.Project_Id, ticketId, at: time.GetUtcNow())).ConfigureAwait(false);
                    }

                    return true;
                }).ConfigureAwait(false);
            if (!decision.Changed && decision.Effects.Count == 0 && runId is not null)
            {
                await db.WriteAsync(async (c, tx) =>
                {
                    await c.ExecuteAsync(new CommandDefinition(
                        """
                        UPDATE step_runs SET status = 'superseded', outcome_code = @code, outcome_detail = @detail, ended_at = @now
                        WHERE id = @runId AND status = 'running'
                        """, new
                        {
                            runId,
                            code = outcome.Code,
                            detail = outcome.Detail,
                            now = Now(),
                        }, tx)).ConfigureAwait(false);
                    await StepAgents.CloseOrphansAsync(c, tx, ticketId, StepAgentStatus.Cancelled, "The step ended before this agent finished.", Now())
                        .ConfigureAwait(false);
                }).ConfigureAwait(false);
            }

            if (needsProof && decision.Changed)
            {
                Track(Task.Run(() => StartFormalAsync(ticketId)));
            }

            if (teamSucceeded && decision.Changed && ImplementTeam is { } team)
            {
                Track(Task.Run(() => team.SucceededAsync(ticketId, runId!)));
            }

            if (passedBeforeExecute && outcome.Kind == OutcomeKind.Blocked && isCurrentAttempt && active?.Workspace_Path is { } errorPath)
            {
                await automation.FireAsync("OnError", new(active.Project_Id, ticketId, errorPath, active.Col)).ConfigureAwait(false);
            }

            if (decision.Changed && decision.State.Column == Column.Done && active?.Workspace_Path is { } path)
            {
                await automation.FireAsync("AfterWorkflowComplete", new(active.Project_Id, ticketId, path, "done")).ConfigureAwait(false);
            }

        }
        catch (WorkflowException ex)
        {
            log.LogWarning("Step {Step} of ticket {Ticket} completed but was not applied: {Code}", step, ticketId, ex.Code);
        }
    }

    internal static string? StringProp(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.GetString() : null;

    internal async Task<string?> TryFingerprintAsync(string path, CancellationToken ct = default)
    {
        try
        {
            return (await workspaces.FingerprintAsync(path, ct).ConfigureAwait(false)).Tree;
        }
        catch (Exception ex) when (ex is WorkspaceException or IOException or InvalidOperationException)
        {
            log.LogWarning("Fingerprint of {Path} failed: {Type}", path, ex.GetType().Name);
            return null;
        }
    }
}
