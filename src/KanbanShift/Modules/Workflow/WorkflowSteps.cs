using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Automation.Contracts;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Memory.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow;

/// <summary>Step execution: start an agent step for the current revision and turn its session result into a StepCompleted command.</summary>
internal sealed partial class WorkflowEngine : IEventHandler
{
    private sealed record StepRow(string Id, string Ticket_Id, string Step, long Attempt, long Revision, long Ticket_Version, long? Plan_Version,
        string Status, string? Session_Id, string? Fingerprint_Start, string Open_Findings_Json, long Started_At)
    {
        public List<FindingThreadDto> OpenFindings => Threads(Open_Findings_Json);
    }

    private const string StepColumns =
        "id, ticket_id, step, attempt, revision, ticket_version, plan_version, status, session_id, fingerprint_start, open_findings_json, started_at";

    private async Task RunEffectsAsync(string ticketId, int revision, IReadOnlyList<WorkflowEffect> effects)
    {
        foreach (var effect in effects)
        {
            try
            {
                switch (effect)
                {
                    case StopStepEffect:
                        await EndStepSessionsAsync(ticketId).ConfigureAwait(false);
                        break;
                    case StartStepEffect start:
                        await StartStepAsync(ticketId, revision, start.Step, start.Note).ConfigureAwait(false);
                        break;
                    default:
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Workflow effect {Effect} failed for ticket {Ticket}.", effect.GetType().Name, ticketId);
            }
        }
    }

    /// <summary>
    /// Cancels the sessions of step runs that were just stopped (their rows are already closed by the command).
    /// When <paramref name="endNonStepSessions"/> is true, also ends any active non-step chat session on the ticket
    /// so the new workflow step can acquire the single-session-per-ticket slot (D17).
    /// </summary>
    private async Task EndStepSessionsAsync(string ticketId, bool endNonStepSessions = false)
    {
        CancelVerification(ticketId);
        List<string> ids;
        HashSet<string> runningStepIds;
        await using (var c = await db.OpenReadAsync().ConfigureAwait(false))
        {
            ids = [.. await c.QueryAsync<string>(new CommandDefinition(
                "SELECT session_id FROM step_runs WHERE ticket_id = @ticketId AND session_id IS NOT NULL AND status IN ('cancelled', 'superseded', 'interrupted') ORDER BY started_at DESC, rowid DESC LIMIT 3",
                new
                {
                    ticketId,
                })).ConfigureAwait(false)];
            runningStepIds = endNonStepSessions
                ? [.. await c.QueryAsync<string>(new CommandDefinition(
                    "SELECT session_id FROM step_runs WHERE ticket_id = @ticketId AND session_id IS NOT NULL AND status = 'running'",
                    new
                    {
                        ticketId,
                    })).ConfigureAwait(false)]
                : [];
        }

        var handled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            handled.Add(id);
            await EndSessionQuietlyAsync(id, SessionStatus.Cancelled, "workflow_stopped").ConfigureAwait(false);
        }

        if (!endNonStepSessions)
        {
            return;
        }

        var ticketSessions = await sessions.ListForTicketAsync(ticketId).ConfigureAwait(false);
        foreach (var s in ticketSessions)
        {
            if (handled.Contains(s.Id) || runningStepIds.Contains(s.Id))
            {
                continue;
            }

            if (s.Status == SessionStatus.Idle)
            {
                await EndSessionQuietlyAsync(s.Id, SessionStatus.Completed, "workflow_started").ConfigureAwait(false);
            }
            else if (s.Status is SessionStatus.Queued or SessionStatus.Starting or SessionStatus.Running or SessionStatus.AwaitingApproval)
            {
                await EndSessionQuietlyAsync(s.Id, SessionStatus.Cancelled, "workflow_stopped").ConfigureAwait(false);
            }
        }
    }

    private async Task EndSessionQuietlyAsync(string sessionId, SessionStatus status, string code)
    {
        try
        {
            var s = await sessions.GetAsync(sessionId).ConfigureAwait(false);
            if (s is not null && s.Status is SessionStatus.Queued or SessionStatus.Starting or SessionStatus.Running or SessionStatus.AwaitingApproval
                    or SessionStatus.Idle)
            {
                await sessions.EndAsync(sessionId, status, code).ConfigureAwait(false);
            }
        }
        catch (SessionException ex)
        {
            log.LogDebug("Ending step session {Session}: {Code}", sessionId, ex.Code);
        }
    }

    private async Task<bool> BeforeStepAsync(string ticketId, int revision, Row row, Column step, CancellationToken ct)
    {
        if (row.Workspace_Path is { } workspace)
        {
            var context = new AutomationContext(row.Project_Id, ticketId, workspace, row.Col);
            var events = new List<string>();
            if (step == Column.Explain && revision == 1)
            {
                events.Add("BeforeWorkflowStart");
            }

            events.Add("BeforeStepStart");
            events.Add(step == Column.Testing ? "BeforeTesting" : "BeforeAgentStart");
            foreach (var name in events)
            {
                if (await automation.FireAsync(name, context, ct).ConfigureAwait(false) is { } reason)
                {
                    await CompleteAsync(ticketId, step, revision, null, new StepOutcome(OutcomeKind.Blocked, "hookFailed", reason)).ConfigureAwait(false);
                    return false;
                }
            }

            var current = await ReadRowAsync(ticketId, ct).ConfigureAwait(false);
            if (current?.Revision != revision || current.Col != row.Col || current.Substate != "running")
            {
                return false;
            }
        }

        return true;
    }

    private async Task StartStepAsync(string ticketId, int revision, Column step, string? note)
    {
        var row = await ReadRowAsync(ticketId, default).ConfigureAwait(false);
        if (row is null || row.State.Revision != revision || row.State.Column != step || row.State.Substate != Contracts.Substate.Running)
        {
            return; // Superseded before it started.
        }

        if (step == Column.Testing)
        {
            await RunVerificationAsync(ticketId, revision, row).ConfigureAwait(false);
            return;
        }

        if (!await BeforeStepAsync(ticketId, revision, row, step, default).ConfigureAwait(false))
        {
            return;
        }

        // A stopped step's session or an idle/active Ask chat session may still hold the ticket slot (D17): end it first.
        await EndStepSessionsAsync(ticketId, endNonStepSessions: true).ConfigureAwait(false);
        var ticket = await tickets.GetAsync(ticketId).ConfigureAwait(false);
        if (ticket is null || row.Workspace_Path is null || KindOf(row.Code_Provider) is not { } codeProvider)
        {
            await CompleteAsync(ticketId, step, revision, null, new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.StepFailed,
                "The ticket or its workspace is missing.")).ConfigureAwait(false);
            return;
        }

        var spec = StepContracts.Spec(step);
        var ac = await ReadAcAsync(ticketId, confirmedOnly: true).ConfigureAwait(false);
        var plan = step switch
        {
            Column.PlanReview => await ReadPlanAsync(ticketId, "draft").ConfigureAwait(false),
            Column.Implement or Column.CodeReview => await ReadPlanAsync(ticketId, "approved").ConfigureAwait(false),
            _ => null,
        };
        var (openFindings, decisions) = await ReadDialogueAsync(ticketId, step, revision).ConfigureAwait(false);
        var sections = StepContracts.BriefSections(spec, new BriefInput(ticket.IssueKey, ticket.Title, ticket.Description, ticket.Version, revision,
            ac?.Items ?? [], ac?.Source == "jira", plan, note)
        {
            OpenFindings = openFindings,
            Decisions = decisions,
            Memory = await memory.RecallAsync(row.Project_Id, ticket.Title + " " + ticket.Description).ConfigureAwait(false),
        });
        var selected = step is Column.PlanReview or Column.CodeReview ? KindOf(row.Review_Provider) ?? codeProvider : codeProvider;
        var skills = await automation.SkillsAsync(row.Project_Id, row.Col, KindDb(selected)).ConfigureAwait(false);
        if (skills.Length > 0)
        {
            sections.Add(new BriefSection(BriefKeys.Skills, "\n<<<UNTRUSTED selected-skills\n" + skills + "\nUNTRUSTED>>>\n"));
        }

        var brief = StepContracts.Join(sections);
        var review = step is Column.PlanReview or Column.CodeReview;
        var provider = review ? KindOf(row.Review_Provider) ?? codeProvider : codeProvider;
        var profile = review && row.Review_Provider is not null ? row.Review_Profile_Id : row.Code_Profile_Id;
        if (await QuotaLimitAsync(provider, profile).ConfigureAwait(false) is { } limit)
        {
            await CompleteAsync(ticketId, step, revision, null, new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.RateLimited, limit)).ConfigureAwait(false);
            return;
        }

        // D15: write workflow steps use the project's default approval level; read-only steps always stay ReadOnly.
        var approvalMode = spec.Mode == AgentMode.Write
            ? await approvalPreferences.GetDefaultAsync(row.Project_Id, provider).ConfigureAwait(false)
            : ApprovalMode.ReadOnly;

        var resume = await ResumableAsync(ticketId, step, revision, provider, profile, spec, sections, approvalMode).ConfigureAwait(false);

        string? fingerprint = null;
        if (step is Column.PlanReview or Column.CodeReview)
        {
            fingerprint = await TryFingerprintAsync(row.Workspace_Path).ConfigureAwait(false);
        }

        var runId = Ulid.NewUlid(time.GetUtcNow());
        try
        {
            var started = await db.WriteAsync(async (c, tx) =>
            {
                // Preparing a brief or waiting for a lease can outlive cancellation or recovery.
                // Check the workflow in the same writer transaction that records this attempt.
                if (!await c.ExecuteScalarAsync<bool>(new CommandDefinition("""
                    SELECT EXISTS(SELECT 1 FROM ticket_workflow
                        WHERE ticket_id=@ticketId AND revision=@revision AND col=@step AND substate='running')
                    """, new { ticketId, revision, step = ColumnDb(step) }, tx)).ConfigureAwait(false))
                {
                    return false;
                }

                var attempt = await c.ExecuteScalarAsync<long>(new CommandDefinition(
                    "SELECT COUNT(*) FROM step_runs WHERE ticket_id = @ticketId AND step = @step AND revision = @revision", new
                    {
                        ticketId,
                        step = ColumnDb(step),
                        revision,
                    }, tx)).ConfigureAwait(false);
                await c.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO step_runs(id, ticket_id, step, attempt, revision, ticket_version, plan_version, status, session_id, brief,
                        brief_sections_json, brief_delta, note, fingerprint_start, open_findings_json, started_at)
                    VALUES (@id, @ticketId, @step, @attempt, @revision, @ticketVersion, @planVersion, 'running', @session, @brief,
                        @sections, @delta, @note, @fingerprint, @open, @now)
                    """, new
                    {
                        id = runId,
                        ticketId,
                        step = ColumnDb(step),
                        attempt = attempt + 1,
                        revision,
                        ticketVersion = ticket.Version,
                        planVersion = plan?.Version,
                        session = resume?.SessionId,
                        brief,
                        sections = StepContracts.Json(sections),
                        delta = resume?.Delta,
                        note,
                        fingerprint,
                        open = StepContracts.Json(openFindings),
                        now = Now(),
                    }, tx)).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
            if (!started)
            {
                return;
            }
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            return; // Another run of this ticket is already running (unique index): this start was superseded.
        }

        if (resume is not null && await ResumeAsync(runId, resume, spec.Mode == AgentMode.Write ? approvalMode : null).ConfigureAwait(false))
        {
            return;
        }

        SessionDto session;
        try
        {
            session = await sessions.StartAsync(new StartSessionRequest(ticketId, provider, spec.Mode, StepContracts.Opening(step, ticket.IssueKey), profile)
            {
                WorkspacePath = row.Workspace_Path,
                SystemPrompt = brief,
                OutputJsonSchema = spec.Schema,
                ApprovalMode = approvalMode,
            }).ConfigureAwait(false);
        }
        catch (SessionException ex)
        {
            var reason = ex.Code == "ticket_busy" ? WorkflowReasons.TicketBusy : WorkflowReasons.ProviderUnavailable;
            await CompleteAsync(ticketId, step, revision, runId, new StepOutcome(OutcomeKind.Blocked, reason, ex.Message)).ConfigureAwait(false);
            return;
        }

        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("UPDATE step_runs SET session_id = @session WHERE id = @id", new
        {
            id = runId,
            session = session.Id,
        }, tx))).ConfigureAwait(false);
    }

    /// <summary>
    /// D5: a subscription profile whose last reported quota is used up until a known reset time does not start another step.
    /// The CLI is not spawned; the user retries after the reset. API key profiles and unknown reset times are not held back.
    /// </summary>
    private async Task<string?> QuotaLimitAsync(ProviderKind provider, string? profileId)
    {
        IReadOnlyList<ProviderStatusDto> all;
        try
        {
            all = await providerRegistry.ListAsync().ConfigureAwait(false);
        }
        catch (ProviderException)
        {
            return null;
        }

        var status = all.FirstOrDefault(p => p.Kind == provider);
        if (status?.Quota is not { Limited: true, ResetsAt: { } resetsAt } || resetsAt <= time.GetUtcNow().ToUnixTimeMilliseconds())
        {
            return null;
        }

        var profile = profileId is null ? status.Profiles.FirstOrDefault(p => p.IsDefault) : status.Profiles.FirstOrDefault(p => p.Id == profileId);
        if (profile is null || profile.AuthMode != ProfileAuthMode.Subscription)
        {
            return null;
        }

        var at = DateTimeOffset.FromUnixTimeMilliseconds(resetsAt).ToLocalTime();
        return $"The {status.DisplayName} usage limit is reached until {at:yyyy-MM-dd HH:mm}. The step did not start; retry it after the limit resets "
               + "(it is not retried automatically).";
    }

    /// <summary>
    /// D17: records why the running step of <paramref name="revision"/> waits (null: it runs now) and tells the board.
    /// A state change clears it, so a stale reason never outlives its step.
    /// </summary>
    private async Task SetWaitingAsync(string ticketId, int revision, string? waiting, string? detail)
    {
        try
        {
            var changed = await db.WriteAsync(async (c, tx) =>
            {
                var projectId = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                    """
                    UPDATE ticket_workflow SET waiting = @waiting, waiting_detail = @detail
                    WHERE ticket_id = @ticketId AND revision = @revision AND substate = 'running'
                        AND (waiting IS NOT @waiting OR waiting_detail IS NOT @detail)
                    RETURNING project_id
                    """, new
                    {
                        ticketId,
                        revision,
                        waiting,
                        detail,
                    }, tx)).ConfigureAwait(false);
                if (projectId is null)
                {
                    return false;
                }

                await EventStore.AppendAsync(c, tx, EventEnvelope.Create(WorkflowEvents.WaitingChanged, new
                {
                    ticketId,
                    waiting,
                    waitingDetail = detail,
                }, projectId, ticketId, at: time.GetUtcNow())).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
            if (changed)
            {
                outbox.Notify();
            }
        }
        catch (ObjectDisposedException)
        {
            // Shutting down: the restart marks the step interrupted, which clears the reason.
        }
    }

    /// <summary>D17: the Sessions queue says why a step's agent session has not launched yet (its status code while queued).</summary>
    private static (string Waiting, string Detail)? SessionWaiting(string? code) => code switch
    {
        SessionQueueCodes.SubscriptionLimit => (WorkflowWaiting.SubscriptionLimit,
            "Waiting for the provider's subscription: another session of this provider is running (one at a time)."),
        SessionQueueCodes.WorkspaceBusy => (WorkflowWaiting.WorkspaceBusy, "Waiting for the workspace: another run is writing in it."),
        SessionQueueCodes.ConcurrencyLimit => (WorkflowWaiting.AgentSlot, "Waiting for a free agent slot: the maximum number of sessions is running."),
        _ => null,
    };

    private sealed record ResumePlan(string SessionId, string Delta);

    private sealed record PreviousRun(string Status, string? Session_Id, string? Brief_Sections_Json);

    /// <summary>
    /// D24: a rerun of the same step in the same revision continues the previous run's session when that session ended cleanly
    /// with the same provider, profile and mode. Only the changed brief sections are sent. Anything else starts a new session.
    /// </summary>
    private async Task<ResumePlan?> ResumableAsync(string ticketId, Column step, int revision, ProviderKind provider, string? profile,
        StepSpec spec, IReadOnlyList<BriefSection> sections, ApprovalMode approvalMode)
    {
        PreviousRun? previous;
        await using (var c = await db.OpenReadAsync().ConfigureAwait(false))
        {
            previous = await c.QueryFirstOrDefaultAsync<PreviousRun>(new CommandDefinition("""
                SELECT status, session_id, brief_sections_json FROM step_runs
                WHERE ticket_id = @ticketId AND step = @step AND revision = @revision
                ORDER BY started_at DESC, rowid DESC LIMIT 1
                """, new
            {
                ticketId,
                step = ColumnDb(step),
                revision,
            })).ConfigureAwait(false);
        }

        if (previous is not { Status: "succeeded" or "rejected" or "failed", Session_Id: { } sessionId, Brief_Sections_Json: { } json })
        {
            return null;
        }

        var session = await sessions.GetAsync(sessionId).ConfigureAwait(false);
        if (session is null || session.Status != SessionStatus.Completed || session.Provider != provider || session.ProfileId != profile
            || session.Mode != spec.Mode)
        {
            return null;
        }

        if (spec.Mode != AgentMode.Write && session.ApprovalMode != ApprovalMode.ReadOnly)
        {
            return null;
        }

        _ = approvalMode;

        List<BriefSection>? before;
        try
        {
            before = JsonSerializer.Deserialize<List<BriefSection>>(json, EventEnvelope.Json);
        }
        catch (JsonException)
        {
            return null;
        }

        if (before is null || StepContracts.Delta(spec, before, sections) is not { } delta)
        {
            return null;
        }

        return new ResumePlan(sessionId, delta);
    }

    /// <summary>Queues the delta on the resumed session. If the session cannot take it, the run falls back to a new session.</summary>
    private async Task<bool> ResumeAsync(string runId, ResumePlan resume, ApprovalMode? writeApprovalMode)
    {
        try
        {
            if (writeApprovalMode is { } mode)
            {
                await sessions.SetApprovalModeAsync(resume.SessionId, mode).ConfigureAwait(false);
            }

            await sessions.SendAsync(resume.SessionId, resume.Delta, MessageDelivery.Queue).ConfigureAwait(false);
            return true;
        }
        catch (SessionException ex)
        {
            log.LogInformation("Step run {Run} could not resume session {Session} ({Code}); starting a new session", runId, resume.SessionId, ex.Code);
            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
                "UPDATE step_runs SET session_id = NULL, brief_delta = NULL WHERE id = @id", new
                {
                    id = runId,
                }, tx))).ConfigureAwait(false);
            return false;
        }
    }

    // ================================================================ session results (outbox)

    public bool CanHandle(string eventType) => eventType is SessionEventTypes.TurnCompleted or SessionEventTypes.Changed or TicketEvents.VersionCreated;

    public async Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        if (envelope.Type == TicketEvents.VersionCreated)
        {
            await OnTicketVersionAsync(envelope, ct).ConfigureAwait(false);
            return;
        }

        if (envelope.SessionId is not { } sessionId)
        {
            return;
        }

        var p = envelope.Payload;
        if (envelope.Type == SessionEventTypes.Changed)
        {
            var status = p.TryGetProperty("status", out var s) ? s.GetString() : null;
            var queueCode = p.TryGetProperty("code", out var qc) ? qc.GetString() : null;
            if ((status == "queued" && SessionWaiting(queueCode) is not null) || status is "starting" or "running")
            {
                var waitingRun = await FindRunAsync(sessionId, envelope.TicketId, wait: status == "queued", ct).ConfigureAwait(false);
                if (waitingRun is { Status: "running" } && envelope.At >= waitingRun.Started_At)
                {
                    var reason = status == "queued" ? SessionWaiting(queueCode) : null;
                    await SetWaitingAsync(waitingRun.Ticket_Id, (int)waitingRun.Revision, reason?.Waiting, reason?.Detail).ConfigureAwait(false);
                }

                return;
            }

            if (status is "failed" or "cancelled" or "interrupted" or "completed")
            {
                var run = await FindRunAsync(sessionId, envelope.TicketId, wait: false, ct).ConfigureAwait(false);

                // A resumed session (D24) ended its earlier run before this one started: that end is not about this run.
                if (run is { Status: "running" } && envelope.At > run.Started_At)
                {
                    var outcome = status == "failed"
                        ? new StepOutcome(OutcomeKind.Failed, WorkflowReasons.ProviderUnavailable,
                            p.TryGetProperty("code", out var code) ? code.GetString() : "The agent session failed.")
                        : new StepOutcome(OutcomeKind.Interrupted, WorkflowReasons.Cancelled, "The agent session ended before the step finished.");
                    await CompleteAsync(run.Ticket_Id, ColumnOf(run.Step), (int)run.Revision, run.Id, outcome).ConfigureAwait(false);
                }
            }

            return;
        }

        var stepRun = await FindRunAsync(sessionId, envelope.TicketId, wait: true, ct).ConfigureAwait(false);
        if (stepRun is not { Status: "running" })
        {
            return;
        }

        var step = ColumnOf(stepRun.Step);
        var turnStatus = p.TryGetProperty("status", out var ts) ? ts.GetString() : null;
        var isError = p.TryGetProperty("isError", out var ie) && ie.ValueKind == JsonValueKind.True;
        StepOutcome result;
        Learning[] learnings = [];
        if (turnStatus == "interrupted")
        {
            result = new StepOutcome(OutcomeKind.Interrupted, WorkflowReasons.Cancelled, "The step was interrupted.");
        }
        else if (isError || turnStatus is not ("completed" or "success" or null))
        {
            var code = p.TryGetProperty("code", out var cd) ? cd.GetString() : null;
            var message = p.TryGetProperty("message", out var m) ? m.GetString() : null;
            result = code switch
            {
                "auth_expired" => new StepOutcome(OutcomeKind.Failed, WorkflowReasons.ProviderUnavailable, message ?? "The provider sign-in expired."),
                "rate_limited" => new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.RateLimited,
                    "The provider's usage limit was reached. Retry the step after the limit resets (it is not retried automatically)."),
                "provider_policy" => new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.ProviderPolicy,
                    "The provider refused requests from this account. Check its usage policy; to continue on API billing, choose an "
                    + "API key profile in Settings → Providers and retry."),
                _ => new StepOutcome(OutcomeKind.Failed, WorkflowReasons.StepFailed, message ?? "The agent reported an error."),
            };
        }
        else
        {
            var structured = p.TryGetProperty("structured", out var st) && st.ValueKind == JsonValueKind.Object ? JsonNode.Parse(st.GetRawText()) : null;
            result = await JudgeAsync(stepRun, step, structured).ConfigureAwait(false);
            if (structured?["learnings"] is JsonArray items)
            {
                learnings = ReadLearnings(items);
            }
        }

        // End the step's session first: the next step starts a new session on the same ticket (one active session per ticket, D17).
        // Its SessionChanged(completed) is handled after this event, when the run is already closed.
        await EndSessionQuietlyAsync(sessionId, SessionStatus.Completed, "step_completed").ConfigureAwait(false);
        await CompleteAsync(stepRun.Ticket_Id, step, (int)stepRun.Revision, stepRun.Id, result, learnings, (int)stepRun.Ticket_Version).ConfigureAwait(false);
    }

    private Learning[] ReadLearnings(JsonArray items)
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
                        "SELECT EXISTS(SELECT 1 FROM step_runs WHERE ticket_id = @ticketId AND status = 'running' AND session_id IS NULL)",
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
                    var explain = StepContracts.ParseExplain(output);
                    if (explain is null)
                    {
                        return new StepOutcome(OutcomeKind.Invalid, WorkflowReasons.InvalidStructuredOutput, "The Explain answer did not match the schema.");
                    }

                    var confirmed = await ReadAcAsync(run.Ticket_Id, confirmedOnly: true).ConfigureAwait(false);
                    if (confirmed is not null)
                    {
                        return new StepOutcome(OutcomeKind.Passed, null, explain.Summary);
                    }

                    var proposed = explain.AcceptanceCriteria.Take(50).Select((t, i) => new AcItemDto($"AC-{i + 1}", t)).ToList();
                    await db.WriteAsync((c, tx) => UpsertAcAsync(c, tx, run.Ticket_Id, (int)run.Ticket_Version, "kanbanshift", "proposed", proposed, default))
                        .ConfigureAwait(false);
                    return new StepOutcome(OutcomeKind.NeedsAcConfirmation, WorkflowReasons.ConfirmAc,
                        "Jira has no acceptance criteria. Review the proposed ones, edit them and confirm.");
                }

            case Column.Plan:
                {
                    var plan = StepContracts.ParsePlan(output);
                    if (plan is null)
                    {
                        return new StepOutcome(OutcomeKind.Invalid, WorkflowReasons.InvalidStructuredOutput, "The plan did not match the schema.");
                    }

                    if (await CheckResponsesAsync(run, output) is { } invalid)
                    {
                        return invalid;
                    }

                    await SavePlanAsync(run, plan).ConfigureAwait(false);
                    return new StepOutcome(OutcomeKind.Passed);
                }

            case Column.PlanReview:
            case Column.CodeReview:
                return await JudgeReviewAsync(run, step, output).ConfigureAwait(false);
            case Column.Implement:
                return await CheckResponsesAsync(run, output) ?? new StepOutcome(OutcomeKind.Passed);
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

    private async Task SavePlanAsync(StepRow run, StepContracts.PlanOutput plan)
    {
        var hash = StepContracts.Hash(plan.Markdown + "\n" + StepContracts.Json(plan.AcMapping));
        await db.WriteAsync(async (c, tx) =>
        {
            var version = await c.ExecuteScalarAsync<long>(new CommandDefinition("SELECT COALESCE(MAX(version), 0) FROM plans WHERE ticket_id = @ticketId",
                new
                {
                    ticketId = run.Ticket_Id,
                }, tx)).ConfigureAwait(false) + 1;
            await c.ExecuteAsync(new CommandDefinition("UPDATE plans SET status = 'superseded' WHERE ticket_id = @ticketId AND status = 'draft'", new
            {
                ticketId = run.Ticket_Id,
            }, tx)).ConfigureAwait(false);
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
        }).ConfigureAwait(false);
    }

    private async Task<StepOutcome> JudgeReviewAsync(StepRow run, Column step, JsonNode? output)
    {
        var review = StepContracts.ParseReview(output);
        var recheck = run.OpenFindings;
        var followups = ReviewDialogue.ParseFollowups(output, recheck);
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
        var kind = step == Column.PlanReview ? "plan" : "code";
        if (review is null)
        {
            await SaveReviewAsync(run, kind, null, "invalid", [], output, fingerprintEnd).ConfigureAwait(false);
            return new StepOutcome(OutcomeKind.Invalid, WorkflowReasons.InvalidStructuredOutput, "The review did not match the schema.");
        }

        var ac = await ReadAcAsync(run.Ticket_Id, confirmedOnly: true).ConfigureAwait(false);
        var problems = StepContracts.ReviewGate(review, ac?.Items ?? []);
        problems.AddRange(ReviewDialogue.RecheckProblems(recheck, followups!));
        var questions = ReviewDialogue.Questions(review.Findings, recheck, followups!);

        // D11: the review only counts if nothing changed while it ran and it reviewed the current plan / ticket version.
        if (run.Fingerprint_Start is null || fingerprintEnd is null || run.Fingerprint_Start != fingerprintEnd)
        {
            await SaveReviewAsync(run, kind, review, "invalid", ["The workspace changed while the review ran."], output, fingerprintEnd)
                .ConfigureAwait(false);
            return new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.ReviewInvalid, "The workspace changed while the review ran. Retry the review.");
        }

        // D11/D27 final gate: the review counts only on top of matching test evidence. Missing or old evidence is not a code
        // defect: block (Run tests / Retry), never loop back to Implement.
        if (step == Column.CodeReview && row is not null
                                      && await TestEvidenceProblemAsync(run, row.Project_Id, fingerprintEnd).ConfigureAwait(false) is { } evidence)
        {
            await SaveReviewAsync(run, kind, review, "stale", [evidence], output, fingerprintEnd).ConfigureAwait(false);
            return new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.TestEvidenceStale, evidence + " Run the tests again.");
        }

        if (step == Column.PlanReview)
        {
            var plan = await ReadPlanAsync(run.Ticket_Id, "draft").ConfigureAwait(false);
            if (plan is null || plan.Version != run.Plan_Version)
            {
                problems.Add("The reviewed plan is no longer the current plan.");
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
        if (passed && step == Column.PlanReview)
        {
            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
                "UPDATE plans SET status = 'approved', approved_at = @now WHERE ticket_id = @ticketId AND version = @version AND status = 'draft'", new
                {
                    ticketId = run.Ticket_Id,
                    version = run.Plan_Version,
                    now = Now(),
                }, tx))).ConfigureAwait(false);
        }

        return passed ? new StepOutcome(OutcomeKind.Passed, null, review.Summary)
            : new StepOutcome(OutcomeKind.Rejected, "changesRequested", StepContracts.Feedback(review.Summary, problems));
    }

    private Task<int> SaveReviewAsync(StepRow run, string kind, StepContracts.ReviewOutput? review, string effective, IReadOnlyList<string> problems,
        JsonNode? raw, string? fingerprintEnd, IReadOnlyList<FindingFollowupDto>? followups = null, IReadOnlyList<ReviewQuestionDto>? questions = null) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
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
            }, tx)));

    /// <summary>Closes the step run and feeds the outcome to the state machine (a completion of an old revision only marks the run superseded).</summary>
    private async Task CompleteAsync(string ticketId, Column step, int revision, string? runId, StepOutcome outcome, Learning[]? learnings = null, int version = 0)
    {
        try
        {
            var active = await ReadRowAsync(ticketId, default).ConfigureAwait(false);
            if (active is { Workspace_Path: { } workspace, Substate: "running" } && active.Revision == revision && active.State.Column == step)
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
                        "SELECT fingerprint_end FROM review_results WHERE step_run_id=@runId AND effective='passed'", new { runId }).ConfigureAwait(false);
                    if (reviewed is null || await TryFingerprintAsync(workspace).ConfigureAwait(false) != reviewed)
                    {
                        outcome = new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.TestEvidenceStale, "Files changed after review. Run tests again.");
                    }
                }
                if (outcome.Kind == OutcomeKind.Rejected && step is Column.PlanReview or Column.CodeReview)
                {
                    await automation.FireAsync(step == Column.PlanReview ? "OnPlanRejected" : "OnCodeRejected", context).ConfigureAwait(false);
                }
                else if (outcome.Kind is OutcomeKind.Blocked or OutcomeKind.Failed or OutcomeKind.Invalid)
                {
                    await automation.FireAsync("OnError", context).ConfigureAwait(false);
                }
            }

            var decision = await ExecuteAsync(ticketId, new StepCompletedCommand(step, revision, outcome), "step:" + ColumnDb(step), "system", async (c, tx, row) =>
            {
                if (runId is null)
                {
                    return;
                }

                var state = row.State;
                var current = state.Revision == revision && state.Column == step && state.Substate == Contracts.Substate.Running;
                var status = !current ? "superseded" : outcome.Kind switch
                {
                    OutcomeKind.Passed => "succeeded",
                    OutcomeKind.NeedsAcConfirmation => "succeeded",
                    OutcomeKind.NeedsAnswer => "rejected",
                    OutcomeKind.Rejected => "rejected",
                    OutcomeKind.Invalid => "failed",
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
                if (updated == 1 && status == "succeeded" && learnings is { Length: > 0 })
                {
                    await EventStore.AppendAsync(c, tx, EventEnvelope.Create(MemoryEvents.Proposed,
                        new { runId, version, revision, items = learnings }, row.Project_Id, ticketId, at: time.GetUtcNow())).ConfigureAwait(false);
                }
            }, default).ConfigureAwait(false);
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

    private async Task<string?> TryFingerprintAsync(string path)
    {
        try
        {
            return (await workspaces.FingerprintAsync(path).ConfigureAwait(false)).Tree;
        }
        catch (Exception ex) when (ex is WorkspaceException or IOException or InvalidOperationException)
        {
            log.LogWarning("Fingerprint of {Path} failed: {Type}", path, ex.GetType().Name);
            return null;
        }
    }
}
