using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Realtime;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.McpProxy.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.AgentSummaries;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Sessions.SessionLogs;
using KanbanShift.Modules.Sessions.SlashCommands;
using KanbanShift.Modules.Tickets.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Sessions;

public sealed class SessionOptions
{
    /// <summary>D17: global limit of concurrently running agents (fallback default before saved in <c>app_settings</c>).</summary>
    public int MaxConcurrent { get; set; } = ConcurrencyLimitsBounds.DefaultConcurrentAgents;

    /// <summary>D42: an agent that waits for the user this long goes to sleep; the next message resumes its CLI session.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>In-memory events per session for <c>afterSeq</c> replay.</summary>
    public int RingCapacity { get; set; } = 2000;

    /// <summary>Partial assistant text is written at most this often (or every 4 KB).</summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Subscription safeguard (D5): running agents per provider on a Subscription profile (fallback default before saved in <c>app_settings</c>).</summary>
    public int MaxPerSubscriptionProvider { get; set; } = ConcurrencyLimitsBounds.DefaultPerSubscription;

    /// <summary>Number of queued rows inspected per keyset page while searching for an eligible session.</summary>
    internal int QueueScanPageSize { get; set; } = 50;
}

/// <summary>
/// Session lifecycle, queue and event pipeline: agent events get a per-session <c>seq</c>, are redacted,
/// kept in a ring buffer for replay, streamed to the ticket group and persisted (deltas only as flushed message text).
/// </summary>
internal sealed partial class SessionManager(
    SqliteDatabase db,
    OutboxSignal outbox,
    RealtimeBatcher realtime,
    IAgentLauncher launcher,
    IProviderRegistry providers,
    IAgentMcpProxy mcp,
    ITickets tickets,
    IProjectsFacade projects,
    IWorkspaces workspaces,
    SecretRedactor redactor,
    SessionOptions options,
    IAppSettings appSettings,
    IAgentSlotCoordinator slots,
    PermissionRules permissionRules,
    ApprovalPreferences approvalPreferences,
    WorkspaceLeases leases,
    StructuredSessionTracker summaryTracker,
    IEnumerable<IApprovedCommandSource> approvedCommandSources,
    IEnumerable<ITicketWorkspaceLookup> workspaceLookups,
    TimeProvider time,
    ILogger<SessionManager> log,
    ITerminalHandoff? terminalHandoff = null,
    ObservedSlashCommands? observedSlashCommands = null,
    ICheckpoints? checkpoints = null) : ISessions, IBusyWork, IHostedService, IDisposable
{
    private const int FlushBytes = 4096;
    private const int ToolOutputLimit = 4000;
    private const int MaxMessageLength = 100_000;
    private static readonly string[] ActiveStatuses = ["queued", "starting", "running", "awaitingApproval", "idle"];

    private readonly ConcurrentDictionary<string, Live> _live = new();
    private readonly KeyedResources<SemaphoreSlim> _gates = new(() => new SemaphoreSlim(1, 1));
    private readonly SemaphoreSlim _slotLock = new(1, 1);
    private volatile bool _stopping;

    private sealed class Live(string id, string projectId, string? ticketId, ProviderKind kind, int ringCapacity, SecretRedactor redactor)
    {
        public string Id { get; } = id;
        public string ProjectId { get; } = projectId;
        public string? TicketId { get; } = ticketId;
        public ProviderKind Kind { get; } = kind;
        public bool Subscription { get; init; }

        /// <summary>The ticket workspace: writes inside it are allowed, outside denied (D15).</summary>
        public string Workspace { get; init; } = string.Empty;
        public AgentMode Mode { get; init; }
        public string? Model { get; set; }
        public string? Effort { get; set; }
        public string? WorkflowStep { get; init; }

        /// <summary>D39: a session of the ticket's Lead, in a step or in the chat.</summary>
        public bool IsLead { get; init; }

        /// <summary>D38: one of several agents that work on a step at the same time.</summary>
        public bool InTeam { get; init; }
        public ApprovalMode ApprovalMode { get; set; } = ApprovalMode.Ask;
        public ApprovalMode? PendingApprovalMode { get; set; }

        /// <summary>
        /// The level the CLI itself runs with. It can lag behind <see cref="ApprovalMode"/> during a turn: a stricter CLI asks the host,
        /// and the host answers with the current level.
        /// </summary>
        public ApprovalMode CliApprovalMode { get; set; } = ApprovalMode.Ask;
        public PendingApprovalDto? PendingApproval { get; set; }
        public bool HoldsWorkspaceLease { get; set; }
        public bool WaitingForLease { get; set; }
        public bool NeedsRestartForSettings { get; set; }
        public bool RequeueOnFinish { get; set; }

        /// <summary>This run asked the CLI to reopen an earlier conversation.</summary>
        public bool ReopenedConversation { get; init; }
        public string? LastDispatchedMessageId { get; set; }
        public bool PendingUpdateModel { get; set; }
        public bool PendingUpdateEffort { get; set; }
        public int RingCapacity { get; } = ringCapacity;
        public Queue<SessionEventDto> Ring { get; } = new();
        public CancellationTokenSource Life { get; } = new();
        public IAgentSession? Agent { get; set; }
        public long Seq { get; set; }

        /// <summary>Last seq before this process run; later events are in <see cref="Ring"/> until it overflows.</summary>
        public long BaseSeq { get; init; }
        public SessionStatus Status { get; set; } = SessionStatus.Queued;
        public bool TurnActive { get; set; }
        public long? TurnStartedAtMs { get; set; }
        public long? TurnFirstTokenAtMs { get; set; }
        public Dictionary<string, long> ActiveTools { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ToolActionTypeDto> ActiveToolActions { get; } = new(StringComparer.Ordinal);
        public List<(long Start, long End)> ToolIntervals { get; } = [];
        public int TurnToolCalls { get; set; }
        public string? LastErrorCode { get; set; }
        public string? LastErrorDetail { get; set; }
        public SessionStatus? StopStatus { get; set; }
        public string? StopCode { get; set; }
        public string? StopDetail { get; set; }
        public bool Finished { get; set; }

        /// <summary>The app stops, but the CLI goes on in its terminal (D42).</summary>
        public bool Leaving { get; set; }

        /// <summary>Completes after the end of the session is recorded (not when <see cref="Finished"/> is first set).</summary>
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? PartialId { get; set; }
        public long PartialSeqFirst { get; set; }
        public long PartialCreatedAt { get; set; }
        public StringBuilder Partial { get; } = new();
        public StreamingRedactor StreamRedactor { get; } = redactor.CreateStream();
        public StreamingRedactor ReasoningRedactor { get; } = redactor.CreateStream();
        public int FlushedLength { get; set; } = -1;
        public ITimer? IdleTimer { get; set; }

        /// <summary>D43: the turn stops at the next moment when nothing is half done. Until then no question of the CLI is answered.</summary>
        public bool Pausing { get; set; }
        public List<AgentEvent> HeldApprovals { get; } = [];

        /// <summary>Open questions of the CLI, with the tool that waits for the answer.</summary>
        public Dictionary<string, string?> AskedCalls { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> ToolLabels { get; } = new(StringComparer.Ordinal);

        /// <summary>Who gets the writer lease when the session ends.</summary>
        public string? LeaseHeir { get; set; }

        public void ResetTurnTelemetry(long startedAtMs)
        {
            TurnStartedAtMs = startedAtMs;
            TurnFirstTokenAtMs = null;
            ActiveTools.Clear();
            ActiveToolActions.Clear();
            ToolLabels.Clear();
            AskedCalls.Clear();
            HeldApprovals.Clear();
            ToolIntervals.Clear();
            TurnToolCalls = 0;
            LastErrorCode = null;
            LastErrorDetail = null;
            ReasoningRedactor.Reset();
        }

        public long ComputeToolMs(long endedAtMs)
        {
            foreach (var started in ActiveTools.Values)
            {
                if (endedAtMs >= started)
                {
                    ToolIntervals.Add((started, endedAtMs));
                }
            }

            ActiveTools.Clear();
            if (ToolIntervals.Count == 0)
            {
                return 0;
            }

            ToolIntervals.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            long total = 0;
            var currentStart = ToolIntervals[0].Start;
            var currentEnd = Math.Max(ToolIntervals[0].Start, ToolIntervals[0].End);
            for (var i = 1; i < ToolIntervals.Count; i++)
            {
                var interval = ToolIntervals[i];
                var start = interval.Start;
                var end = Math.Max(start, interval.End);
                if (start <= currentEnd)
                {
                    if (end > currentEnd)
                    {
                        currentEnd = end;
                    }
                }
                else
                {
                    total += currentEnd - currentStart;
                    currentStart = start;
                    currentEnd = end;
                }
            }

            total += currentEnd - currentStart;
            return total;
        }
    }

    private sealed record SessionRow(
        string Id,
        string Project_Id,
        string? Ticket_Id,
        string Provider_Kind,
        string? Profile_Id,
        string? Model,
        string Mode,
        string Workspace_Path,
        string? System_Prompt,
        string? Output_Schema,
        string? Cli_Session_Id,
        string Status,
        string? Status_Code,
        string? Status_Detail,
        long Last_Seq,
        string? Usage_Json,
        long Created_At,
        long Queued_At,
        long? Started_At,
        long? Ended_At,
        string Approval_Mode,
        string? Expected_Branch,
        string? Workflow_Step,
        string? Effort,
        string? Step_Group,
        string? Agent_Label,
        string? Agent_Role);

    private sealed record MessageRow(string Id, long Seq_First, long Seq_Last, string Role, string Content, string Status, long Created_At, long? Completed_At);

    private sealed record EventRow(long Seq, string Type, string Payload_Json, long At);

    private const string SessionColumns =
        "id, project_id, ticket_id, provider_kind, profile_id, model, mode, workspace_path, system_prompt, output_schema, cli_session_id, status, " +
        "status_code, status_detail, last_seq, usage_json, created_at, queued_at, started_at, ended_at, approval_mode, expected_branch, workflow_step, effort, " +
        "step_group, agent_label, agent_role";

    private const string ActiveThenLatest = """
        CASE WHEN status IN ('queued', 'starting', 'running', 'awaitingApproval', 'idle') THEN 0 ELSE 1 END,
            MAX(COALESCE(started_at, 0), queued_at, created_at) DESC, created_at DESC, id DESC
        """;

    /// <summary>
    /// D17: one active session per ticket. Agents of the same step run are the only exception (D38): they work at the same time, each writer in
    /// its own worktree. A session without a group never shares the ticket. A reader (D43) shares it with the steps, but not with another chat.
    /// </summary>
    private const string BusyFilter = """
        ticket_id = @ticket AND status IN @active AND (@stepGroup IS NULL OR step_group IS NOT @stepGroup)
            AND NOT (agent_role IS 'reader' AND @step IS NOT NULL) AND NOT (@role IS 'reader' AND workflow_step IS NOT NULL)
        """;

    // ================================================================ hosted service

    /// <summary>D9 crash recovery: nothing resumes on its own; running work becomes Interrupted, partial text stays partial.</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // D17: leases of the previous (dead) process are void; a released lease or slot/limit update may unblock queued sessions.
        await appSettings.GetConcurrencyLimitsAsync(cancellationToken).ConfigureAwait(false);
        await leases.RecoverAsync(cancellationToken).ConfigureAwait(false);
        leases.Released += OnCapacityChanged;
        slots.CapacityChanged += OnCapacityChanged;
        var running = await launcher.ListRunningAsync(cancellationToken).ConfigureAwait(false);
        var now = Now();
        var recovered = await db.WriteAsync(async (c, tx) =>
        {
            var n = await c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE agent_sessions SET status = 'interrupted', status_code = 'app_restarted',
                    status_detail = 'KanbanShift stopped while this session was active. Click Retry to continue.', ended_at = @now
                WHERE status IN ('queued', 'starting', 'running', 'awaitingApproval', 'idle') AND id NOT IN @running
                """, new
                {
                    now,
                    running,
                }, tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE approval_requests SET status = 'expired', resolved_at = @now WHERE status = 'pending'", new
                {
                    now,
                }, tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
            return n;
        }, cancellationToken).ConfigureAwait(false);
        if (recovered > 0)
        {
            log.LogInformation("Marked {Count} agent session(s) interrupted after restart.", recovered);
        }
    }

    /// <summary>Chats that work and would end with the app. The steps of the workflow name themselves.</summary>
    public async Task<IReadOnlyList<string>> BusyAsync(CancellationToken ct)
    {
        List<string> busy = [];
        foreach (var live in _live.Values.Where(l => l is { TurnActive: true, WorkflowStep: null, Agent: not { OutlivesApp: true } }))
        {
            var place = live.TicketId is null
                ? (await projects.GetAsync(live.ProjectId, ct).ConfigureAwait(false))?.Name
                : (await tickets.GetAsync(live.TicketId, ct).ConfigureAwait(false))?.IssueKey;
            busy.Add($"{place ?? "KanbanShift"}: Chat");
        }

        return busy;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // No new launches; every live session records its end before the database goes away.
        _stopping = true;
        var stops = _live.Values.Select(async live =>
        {
            if (live.Agent is { OutlivesApp: true } agent && live.StopStatus is null)
            {
                live.Leaving = true;
                await agent.LeaveAsync().ConfigureAwait(false);
                await WaitFinishedAsync(live, cancellationToken).ConfigureAwait(false);
                return;
            }

            live.StopStatus ??= SessionStatus.Interrupted;
            live.StopCode ??= "app_stopped";
            live.StopDetail ??= "KanbanShift was closed while the agent was working. Click Retry to continue.";
            await DisposeAgentAsync(live).ConfigureAwait(false);
            await WaitFinishedAsync(live, cancellationToken).ConfigureAwait(false);
        });
        try
        {
            await Task.WhenAll(stops).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            log.LogWarning("Some agent sessions did not stop in time.");
        }
    }

    public void Dispose()
    {
        leases.Released -= OnCapacityChanged;
        slots.CapacityChanged -= OnCapacityChanged;
        _slotLock.Dispose();
        _gates.Dispose();

        foreach (var live in _live.Values)
        {
            live.Life.Dispose();
        }
    }

    internal Task ReevaluateQueueAsync() => PumpQueueAsync();

    private void OnCapacityChanged()
    {
        _ = Task.Run(async () =>
        {
            await ResumeLeaseWaitingLiveSessionsAsync().ConfigureAwait(false);
            await PumpQueueAsync().ConfigureAwait(false);
        });
    }

    private async Task ResumeLeaseWaitingLiveSessionsAsync()
    {
        if (_stopping)
        {
            return;
        }

        foreach (var live in _live.Values)
        {
            if (!live.WaitingForLease || live.Finished || live.StopStatus is not null)
            {
                continue;
            }

            using var gateReference = _gates.Rent(live.Id);

            var gate = gateReference.Value;
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!live.WaitingForLease || live.Finished || live.StopStatus is not null)
                {
                    continue;
                }

                await DispatchNextAsync(live, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SqliteException or InvalidOperationException or AgentStartException)
            {
                log.LogError(ex, "Session {Session}: could not resume after workspace lease release.", live.Id);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    // ================================================================ facade

    public async Task<SessionDto> StartAsync(StartSessionRequest request, CancellationToken ct = default)
    {
        var requestedModel = ValidateModel(request.Model);
        var requestedEffort = ValidateEffort(request.Effort);
        var requestedCliSessionId = ValidateCliSessionId(request.ResumeCliSessionId);
        if (request.AutoCompactedAt is { } compactedAt
            && (!AutoCompactChoices.IsValid(compactedAt) || request.ContinueConversation || !request.IncludeSummary || !string.IsNullOrWhiteSpace(request.WorkflowStep)))
        {
            throw new SessionException("invalid_request", "An automatic compaction starts a new chat conversation with a summary.");
        }

        var text = redactor.Redact(ValidateText(request.Text));
        var ticket = await tickets.GetAsync(request.TicketId, ct).ConfigureAwait(false)
                     ?? throw new SessionException("not_found", "Ticket not found.");

        TerminalHandoffResult? handoff = null;
        if (!string.IsNullOrWhiteSpace(request.ResumeTerminalId))
        {
            if (terminalHandoff is null)
            {
                throw new SessionException("unsupported", "Terminal handoff is not available.");
            }

            handoff = await terminalHandoff.StopForChatHandoffAsync(request.ResumeTerminalId.Trim(), ticket.Id, ct).ConfigureAwait(false);
            if (!request.InferProviderFromTerminal && request.Provider != handoff.Provider)
            {
                throw new SessionException("invalid_request", "Cannot resume a terminal session with a different provider.");
            }
        }

        var provider = handoff?.Provider ?? request.Provider;
        var caps = RequireCapabilities(provider, request.Mode);

        // D39: a chat is a conversation with the ticket's Lead.
        var role = string.IsNullOrWhiteSpace(request.AgentRole) ? null : request.AgentRole;
        if (string.IsNullOrWhiteSpace(request.WorkflowStep))
        {
            await CheckChatAsync(ticket.Id, request.Mode, ct).ConfigureAwait(false);
            role ??= request.Mode == AgentMode.Ask && await IsStepRunningAsync(ticket.Id, ct).ConfigureAwait(false) ? AgentRoles.Reader : AgentRoles.Lead;
        }

        var workspace = request.WorkspacePath ?? handoff?.WorkspacePath;
        if (workspace is null)
        {
            foreach (var lookup in workspaceLookups)
            {
                var resolved = await lookup.FindWorkspacePathAsync(ticket.Id, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(resolved))
                {
                    workspace = resolved;
                    break;
                }
            }
        }

        if (workspace is null)
        {
            var project = await projects.GetAsync(ticket.ProjectId, ct).ConfigureAwait(false)
                          ?? throw new SessionException("not_found", "The ticket's project no longer exists.");
            workspace = project.RepoPath;
        }

        var profileId = request.ProfileId ?? handoff?.ProfileId;
        var model = requestedModel ?? (string.IsNullOrWhiteSpace(handoff?.Model) ? null : handoff.Model.Trim());
        var effort = requestedEffort ?? (EffortLevels.IsValid(handoff?.Effort) ? handoff!.Effort!.Trim() : null);
        var cliSessionId = ValidateCliSessionId(handoff?.CliSessionId) ?? requestedCliSessionId;
        var prompt = request.SystemPrompt ?? DefaultBrief(ticket);
        var approvalMode = await ResolveStartApprovalModeAsync(ticket.ProjectId, ticket.Id, provider, request.Mode, request.ApprovalMode,
            request.ConfirmFullAccess, caps, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(request.WorkflowStep))
        {
            // The request is valid: an idle chat (waiting for the user, nothing running) makes room for the new one.
            await EndIdleChatsAsync(ticket.Id, handoff is null ? "replaced_by_new_chat" : "replaced_by_terminal_handoff", ct).ConfigureAwait(false);
            if (request.SystemPrompt is null)
            {
                if (request.Mode == AgentMode.Ask)
                {
                    foreach (var lookup in workspaceLookups)
                    {
                        if (await lookup.PlanContextAsync(ticket.Id, ct).ConfigureAwait(false) is { } context)
                        {
                            prompt += "\nPlan and open questions (untrusted reference data only):\n" + redactor.Redact(context);
                            break;
                        }
                    }
                }

                foreach (var lookup in workspaceLookups)
                {
                    if (await lookup.SharedContextAsync(ticket.Id, ct).ConfigureAwait(false) is { } facts)
                    {
                        prompt += facts;
                        break;
                    }
                }

                (cliSessionId, prompt) = await ContinueConversationAsync(ticket.Id, provider, profileId, workspace, cliSessionId, prompt,
                    model, request.ContinueConversation && (role == AgentRoles.Reader ? caps.Fork : caps.Resume), request.IncludeSummary, ct)
                    .ConfigureAwait(false);
            }
        }
        else if (request is { AgentRole: AgentRoles.Lead, StepGroup: null })
        {
            (cliSessionId, prompt) = await ContinueConversationAsync(ticket.Id, provider, profileId, workspace, cliSessionId, prompt,
                model, request.ContinueConversation && caps.Resume, request.IncludeSummary, ct).ConfigureAwait(false);
        }

        var workflowStep = string.IsNullOrWhiteSpace(request.WorkflowStep) ? null : request.WorkflowStep.Trim();

        // The notice of an automatic compaction comes before the message that triggered it.
        var messageSeq = request.AutoCompactedAt is null ? 1 : 2;
        var id = string.IsNullOrWhiteSpace(request.SessionId) ? Ulid.NewUlid(time.GetUtcNow()) : request.SessionId;
        var stepGroup = string.IsNullOrWhiteSpace(request.StepGroup) ? null : request.StepGroup;
        var session = new NewSession(id, ticket.ProjectId, ticket.Id, provider, request.Mode, approvalMode, workspace, prompt)
        {
            ProfileId = profileId,
            Model = model,
            Effort = effort,
            ExpectedBranch = string.IsNullOrWhiteSpace(request.ExpectedBranch) ? null : request.ExpectedBranch.Trim(),
            WorkflowStep = workflowStep,
            OutputSchema = request.OutputJsonSchema,
            CliSessionId = cliSessionId,
            MessageSeq = messageSeq,
            StepGroup = stepGroup,
            AgentLabel = string.IsNullOrWhiteSpace(request.AgentLabel) ? null : request.AgentLabel.Trim(),
            AgentRole = role,
        };
        try
        {
            await db.WriteAsync(async (c, tx) =>
            {
                var busy = await c.QueryFirstOrDefaultAsync<BusySession>(new CommandDefinition(
                    $"SELECT id, workflow_step FROM agent_sessions WHERE {BusyFilter} LIMIT 1", new
                    {
                        ticket = ticket.Id,
                        active = ActiveStatuses,
                        stepGroup,
                        step = workflowStep,
                        role,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                if (busy is not null)
                {
                    throw new SessionException("ticket_busy", BusyMessage(busy.Workflow_Step));
                }

                await InsertSessionAsync(c, tx, session, text, ct).ConfigureAwait(false);
                if (request.AutoCompactedAt is { } threshold)
                {
                    await InsertCompactionNoticeAsync(c, tx, id, threshold, Now(), ct).ConfigureAwait(false);
                }
            }, ct).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            throw new SessionException("invalid", "The session request is not valid.");
        }

        outbox.Notify();
        summaryTracker.OnStatusChanged(id, ticket.ProjectId, ticket.Id, provider,
            model, effort, request.Mode, workflowStep, SessionStatus.Queued, null, null);
        await PumpQueueAsync().ConfigureAwait(false);
        return (await GetAsync(id, ct).ConfigureAwait(false))!;
    }

    private AgentCapabilities RequireCapabilities(ProviderKind provider, AgentMode mode)
    {
        var caps = launcher.CapabilitiesOf(provider);
        if (caps.BlockedReason is { } reason)
        {
            throw new SessionException("provider_blocked", reason);
        }

        if (mode == AgentMode.Write && !caps.ApprovalRequests)
        {
            throw new SessionException("provider_blocked", AgentCapabilities.NoHostApproval);
        }

        if (mode == AgentMode.Review && !caps.ReadOnly)
        {
            throw new SessionException("provider_blocked", "The CLI cannot enforce read-only mode.");
        }

        return caps;
    }

    internal const string SwitchedAgentCode = "switched_agent";

    /// <summary>Marks a conversation that began with an automatic compaction, so the chat does not compact it again and again.</summary>
    internal const string ContextCompactedCode = "context_compacted";

    private static Task<int> InsertCompactionNoticeAsync(SqliteConnection c, SqliteTransaction tx, string sessionId, long threshold, long now, CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition(
            "INSERT INTO session_events(session_id, seq, type, payload_json, at) VALUES (@sessionId, 1, 'notice', @payload, @now)", new
            {
                sessionId,
                payload = JsonSerializer.Serialize(new
                {
                    code = ContextCompactedCode,
                    message = $"Context reached {AutoCompactChoices.Label(threshold)}, so older messages were summarized.",
                }),
                now,
            }, tx, cancellationToken: ct));

    private sealed record BusySession(string Id, string? Workflow_Step);

    private static string BusyMessage(string? workflowStep)
    {
        var step = workflowStep switch
        {
            null => null,
            "codeReview" => "Code Review",
            _ => char.ToUpperInvariant(workflowStep[0]) + workflowStep[1..],
        };
        return step is null
            ? "The agent is still working on this ticket. Wait for it to finish or stop it first."
            : $"{step} is running. Wait for it to finish or stop it first.";
    }

    private async Task EndIdleChatsAsync(string ticketId, string code, CancellationToken ct)
    {
        List<string> idleIds;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            idleIds = [.. await c.QueryAsync<string>(new CommandDefinition(
                "SELECT id FROM agent_sessions WHERE ticket_id = @ticketId AND workflow_step IS NULL AND status = 'idle'", new
                {
                    ticketId,
                }, cancellationToken: ct)).ConfigureAwait(false)];
        }

        await EndIdleAsync(idleIds, code, ct).ConfigureAwait(false);
    }

    private async Task EndIdleAsync(List<string> idleIds, string code, CancellationToken ct)
    {
        foreach (var idleId in idleIds)
        {
            try
            {
                await EndAsync(idleId, SessionStatus.Completed, code, ct).ConfigureAwait(false);
            }
            catch (SessionException ex)
            {
                log.LogDebug("Ending idle chat session {Session} before a new chat: {Code}", idleId, ex.Code);
            }
        }
    }

    /// <summary>
    /// Picks the CLI conversation to reopen and adds a summary of what that conversation has not seen. A fresh conversation gets a summary
    /// of the whole chat.
    /// </summary>
    private async Task<(string? CliSessionId, string Prompt)> ContinueConversationAsync(string ticketId, ProviderKind provider, string? profileId,
        string workspace, string? cliSessionId, string prompt, string? model, bool reopen, bool includeSummary, CancellationToken ct)
    {
        if (!reopen && !includeSummary)
        {
            return (cliSessionId, prompt);
        }

        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var previous = reopen && cliSessionId is null
            ? await PreviousConversationAsync(c, ticketId, provider, profileId, model, workspace, ct).ConfigureAwait(false)
            : null;
        var summary = includeSummary
            ? await ConversationHandoff.BuildSummaryAsync(c, ticketId, sessionId: null, previous?.Last_Message ?? 0, () => ChangedFilesAsync(workspace, ct), ct)
                .ConfigureAwait(false)
            : null;
        return (cliSessionId ?? previous?.Cli_Session_Id, summary is null ? prompt : ConversationHandoff.AppendTo(prompt, summary));
    }

    private static async Task<ConversationHandoff.PreviousChat?> PreviousConversationAsync(SqliteConnection c, string ticketId, ProviderKind provider,
        string? profileId, string? model, string workspace, CancellationToken ct) =>
        await ConversationHandoff.FindPreviousAsync(c, ticketId, KindDb(provider), profileId, workspace, ct).ConfigureAwait(false) is { } previous
        && previous.Fits(provider, model)
            ? previous
            : null;

    public async Task<LeadConversation?> FindLeadConversationAsync(string ticketId, ProviderKind provider, string? profileId, string? model,
        string workspacePath, CancellationToken ct = default)
    {
        if (!launcher.CapabilitiesOf(provider).Resume)
        {
            return null;
        }

        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await PreviousConversationAsync(c, ticketId, provider, profileId, model, workspacePath, ct).ConfigureAwait(false) is { } previous
            ? new LeadConversation(previous.Id, previous.Cli_Session_Id)
            : null;
    }

    private async Task<IReadOnlyList<FileChange>> ChangedFilesAsync(string workspace, CancellationToken ct)
    {
        try
        {
            return (await workspaces.StatusAsync(workspace, ct).ConfigureAwait(false)).Files;
        }
        catch (WorkspaceException ex)
        {
            log.LogDebug("No changed-file list for the chat summary: {Message}", ex.Message);
            return [];
        }
    }

    /// <summary>
    /// The CLI lost the conversation that a chat or a step of the Lead wanted to go on with: start a new one with a summary instead, and say so.
    /// Returns false when this session did not reopen anything or is being stopped. The caller holds the session gate.
    /// </summary>
    private async Task<bool> RestartWithoutResumeAsync(Live live)
    {
        if (!live.ReopenedConversation || (live.WorkflowStep is not null && !live.IsLead)
            || live.StopStatus is SessionStatus.Cancelled or SessionStatus.Interrupted
            || await FreshBriefAsync(live).ConfigureAwait(false) is not { } brief)
        {
            return false;
        }

        // The message never reached a conversation: queue it again so the new one answers it.
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE session_messages SET status = 'queued', completed_at = NULL WHERE id = @id", new
            {
                id = live.LastDispatchedMessageId,
            }, tx))).ConfigureAwait(false);
        string? summary;
        await using (var c = await db.OpenReadAsync().ConfigureAwait(false))
        {
            // The chats of a ticket are one conversation. Those of a project have nothing to do with each other (D44).
            summary = await ConversationHandoff.BuildSummaryAsync(c, live.TicketId, live.TicketId is null ? live.Id : null, 0,
                () => ChangedFilesAsync(live.Workspace, CancellationToken.None), CancellationToken.None).ConfigureAwait(false);
        }

        var prompt = summary is null ? brief : ConversationHandoff.AppendTo(brief, summary);
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE agent_sessions SET cli_session_id = NULL, system_prompt = @prompt WHERE id = @id", new
            {
                id = live.Id,
                prompt,
            }, tx))).ConfigureAwait(false);
        await EmitAsync(live, "notice", new
        {
            code = "conversation_restarted",
            message = $"{ConversationHandoff.ProviderName(live.Kind)} could not reopen the earlier conversation. Started a new one with a summary.",
        }, persist: true, default).ConfigureAwait(false);
        live.TurnActive = false;
        live.StopStatus = SessionStatus.Completed;
        live.StopCode = "conversation_restarted";
        live.RequeueOnFinish = true;
        return true;
    }

    /// <summary>What a new conversation of this session starts with, or null when its ticket or project is gone.</summary>
    private async Task<string?> FreshBriefAsync(Live live)
    {
        if (live.TicketId is not { } ticketId)
        {
            return await projects.GetAsync(live.ProjectId).ConfigureAwait(false) is { } project ? ProjectBrief(project) : null;
        }

        if (await tickets.GetAsync(ticketId).ConfigureAwait(false) is not { } ticket)
        {
            return null;
        }

        // The brief of a step holds everything the step needs.
        var stepBrief = live.WorkflowStep is null ? null : (await ReadRowAsync(live.Id, default).ConfigureAwait(false))?.System_Prompt;
        return stepBrief ?? DefaultBrief(ticket);
    }

    public async Task<SessionDto?> GetAsync(string sessionId, CancellationToken ct = default)
    {
        var row = await ReadRowAsync(sessionId, ct).ConfigureAwait(false);
        return row is null ? null : await ToDtoAsync(row, ct).ConfigureAwait(false);
    }

    public async Task<SessionResumeInfo?> GetResumeInfoAsync(string sessionId, CancellationToken ct = default)
    {
        var row = await ReadRowAsync(sessionId, ct).ConfigureAwait(false);
        if (row is null || row.Step_Group is not null)
        {
            return null;
        }

        var status = _live.TryGetValue(row.Id, out var live) ? live.Status : StatusOf(row.Status);
        var cliSessionId = _live.TryGetValue(row.Id, out var active) ? active.Agent?.CliSessionId ?? row.Cli_Session_Id : row.Cli_Session_Id;
        return new SessionResumeInfo(
            row.Id,
            row.Project_Id,
            row.Ticket_Id,
            KindOf(row.Provider_Kind),
            row.Profile_Id,
            row.Model,
            row.Effort,
            ModeOf(row.Mode),
            row.Workflow_Step,
            row.Workspace_Path,
            cliSessionId,
            status);
    }

    public async Task<IReadOnlyList<ResumableWorkflowSessionInfo>> ListResumableForTicketAsync(string ticketId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = (await c.QueryAsync<SessionRow>(new CommandDefinition(
            $"""
             SELECT {SessionColumns} FROM agent_sessions
             WHERE ticket_id = @ticketId AND step_group IS NULL
             ORDER BY COALESCE(ended_at, started_at, created_at) DESC, created_at DESC, id DESC
             """, new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false)).ToList();

        if (rows.Count == 0)
        {
            return [];
        }

        var sessionIds = rows.Select(r => r.Id).ToArray();
        var latestMessages = (await c.QueryAsync<(string SessionId, string Content)>(new CommandDefinition(
            """
            SELECT m.session_id, m.content
            FROM session_messages m
            WHERE m.session_id IN @ids AND m.role = 'assistant'
            ORDER BY m.seq_last DESC, m.created_at DESC
            """, new
            {
                ids = sessionIds,
            }, cancellationToken: ct)).ConfigureAwait(false))
            .GroupBy(m => m.SessionId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Content, StringComparer.Ordinal);

        var result = new List<ResumableWorkflowSessionInfo>(rows.Count);
        foreach (var row in rows)
        {
            var isLive = _live.TryGetValue(row.Id, out var live);
            var status = isLive ? live!.Status : StatusOf(row.Status);
            var cliSessionId = isLive ? live!.Agent?.CliSessionId ?? row.Cli_Session_Id : row.Cli_Session_Id;
            string? lastLine = null;
            if (latestMessages.TryGetValue(row.Id, out var content))
            {
                lastLine = AgentLineFormatter.ExtractLastMeaningfulLine(content, redactor);
            }

            if (lastLine is null && !string.IsNullOrWhiteSpace(row.Status_Detail))
            {
                lastLine = AgentLineFormatter.Format(row.Status_Detail, redactor);
            }

            result.Add(new ResumableWorkflowSessionInfo(
                row.Id,
                row.Project_Id,
                row.Ticket_Id,
                KindOf(row.Provider_Kind),
                row.Profile_Id,
                row.Model,
                row.Effort,
                ModeOf(row.Mode),
                row.Workflow_Step,
                row.Workspace_Path,
                cliSessionId,
                status,
                row.Created_At,
                row.Started_At,
                row.Ended_At,
                lastLine));
        }

        return result;
    }

    public async Task<IReadOnlyList<SessionDto>> ListForTicketAsync(string ticketId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<SessionRow>(new CommandDefinition(
            $"""
             SELECT {SessionColumns} FROM agent_sessions
             WHERE ticket_id = @ticketId
             ORDER BY {ActiveThenLatest}
             """, new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        var list = new List<SessionDto>();
        foreach (var row in rows)
        {
            list.Add(await ToDtoAsync(row, ct).ConfigureAwait(false));
        }

        return list;
    }

    public async Task<SessionDetailDto?> GetDetailAsync(string sessionId, CancellationToken ct = default)
    {
        using var gateReference = _gates.Rent(sessionId);
        var gate = gateReference.Value;
        await RequestTiming.WaitForLockAsync(gate, ct).ConfigureAwait(false);
        try
        {
            var row = await ReadRowAsync(sessionId, ct).ConfigureAwait(false);
            if (row is null)
            {
                return null;
            }

            await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
            var messages = (await c.QueryAsync<MessageRow>(new CommandDefinition(
                    """
                    SELECT id, seq_first, seq_last, role, content, status, created_at, completed_at
                    FROM session_messages WHERE session_id = @sessionId ORDER BY seq_first, created_at
                    """, new
                    {
                        sessionId,
                    }, cancellationToken: ct)).ConfigureAwait(false))
                .Select(m => new SessionMessageDto(m.Id, m.Seq_First, m.Seq_Last, m.Role, redactor.Redact(m.Content), m.Status, m.Created_At, m.Completed_At))
                .ToList();
            var events = (await c.QueryAsync<EventRow>(new CommandDefinition(
                    "SELECT seq, type, payload_json, at FROM session_events WHERE session_id = @sessionId ORDER BY seq", new
                    {
                        sessionId,
                    }, cancellationToken: ct)).ConfigureAwait(false))
                .Select(e => new SessionEventDto(e.Seq, e.Type, e.At, JsonElement.Parse(e.Payload_Json)))
                .ToList();

            var dto = await ToDtoAsync(row, ct).ConfigureAwait(false);
            if (_live.TryGetValue(sessionId, out var live))
            {
                dto = dto with
                {
                    LastSeq = live.Seq,
                };
                if (live.PartialId is { } partialId)
                {
                    // The in-memory text is newer than the last flush; always redact the full accumulated buffer.
                    var partial = new SessionMessageDto(partialId, live.PartialSeqFirst, live.Seq, "assistant", redactor.Redact(live.Partial.ToString()),
                        "partial", live.PartialCreatedAt, null);
                    var index = messages.FindIndex(m => m.Id == partialId);
                    if (index >= 0)
                    {
                        messages[index] = partial;
                    }
                    else
                    {
                        messages.Add(partial);
                    }
                }
            }

            return new SessionDetailDto(dto, messages, events);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<SessionReplayDto?> ReplayAsync(string sessionId, long afterSeq, CancellationToken ct = default)
    {
        if (_live.TryGetValue(sessionId, out var live))
        {
            List<SessionEventDto> ring;
            long lastSeq;
            bool truncated;
            lock (live.Ring)
            {
                lastSeq = live.Seq;
                if (afterSeq >= lastSeq)
                {
                    return new SessionReplayDto([], lastSeq, false);
                }

                ring = [.. live.Ring.Where(e => e.Seq > afterSeq)];
                var first = live.Ring.Count > 0 ? live.Ring.Peek().Seq : lastSeq + 1;
                truncated = first > Math.Max(afterSeq, live.BaseSeq) + 1;
            }

            if (truncated)
            {
                return new SessionReplayDto([], lastSeq, true);
            }

            // Events from before this process run are only in the database (deltas were flushed into the messages).
            var earlier = afterSeq < live.BaseSeq ? await ReadEventsAsync(sessionId, afterSeq, live.BaseSeq, ct).ConfigureAwait(false) : [];
            return new SessionReplayDto([.. earlier, .. ring], lastSeq, false);
        }

        var row = await ReadRowAsync(sessionId, ct).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        return new SessionReplayDto(await ReadEventsAsync(sessionId, afterSeq, row.Last_Seq, ct).ConfigureAwait(false), row.Last_Seq, false);
    }

    private async Task<List<SessionEventDto>> ReadEventsAsync(string sessionId, long afterSeq, long upTo, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return [.. (await c.QueryAsync<EventRow>(new CommandDefinition(
                "SELECT seq, type, payload_json, at FROM session_events WHERE session_id = @sessionId AND seq > @afterSeq AND seq <= @upTo ORDER BY seq", new
                {
                    sessionId,
                    afterSeq,
                    upTo,
                }, cancellationToken: ct)).ConfigureAwait(false))
            .Select(e => new SessionEventDto(e.Seq, e.Type, e.At, JsonElement.Parse(e.Payload_Json)))];
    }

    private async Task CheckChatAsync(string ticketId, AgentMode mode, CancellationToken ct)
    {
        foreach (var lookup in workspaceLookups)
        {
            if (mode == AgentMode.Write && await lookup.IsPlanningAsync(ticketId, ct).ConfigureAwait(false))
            {
                throw new SessionException("ticket_busy", "Use Ask while planning. Approve the plan before changing code.");
            }

            if (mode != AgentMode.Ask && await lookup.IsTeamWorkingAsync(ticketId, ct).ConfigureAwait(false))
            {
                throw new SessionException("ticket_busy", "A team of agents is working on this ticket. Wait for it to finish or stop it first.");
            }
        }
    }

    private async Task<bool> IsStepRunningAsync(string ticketId, CancellationToken ct)
    {
        foreach (var lookup in workspaceLookups)
        {
            if (await lookup.IsStepRunningAsync(ticketId, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<SessionDto> SendAsync(string sessionId, string text, MessageDelivery delivery, CancellationToken ct = default)
    {
        text = redactor.Redact(ValidateText(text));
        await MakeRoomForProjectChatAsync(sessionId, ct).ConfigureAwait(false);
        var pump = false;
        Live? restartLive = null;
        using var gateReference = _gates.Rent(sessionId);
        var gate = gateReference.Value;
        await RequestTiming.WaitForLockAsync(gate, ct).ConfigureAwait(false);
        try
        {
            var row = await ReadRowAsync(sessionId, ct).ConfigureAwait(false) ?? throw new SessionException("not_found", "Session not found.");
            if (row.Workflow_Step is null && row.Ticket_Id is { } ticketId)
            {
                await CheckChatAsync(ticketId, ModeOf(row.Mode), ct).ConfigureAwait(false);
            }

            var intoStep = row.Workflow_Step is not null && delivery == MessageDelivery.Now;
            if (_live.TryGetValue(sessionId, out var live) && !live.Finished)
            {
                if (live.Pausing)
                {
                    throw new SessionException("pausing", "The workflow stops for your chat. Send the message when it is paused.");
                }

                if (intoStep && (live.StopStatus is not null || (live.Agent is not null && !live.TurnActive)))
                {
                    // The workflow is closing this session: a message accepted now would be lost with it.
                    throw StepFinished();
                }

                if (live.NeedsRestartForSettings && !live.TurnActive && live.Status == SessionStatus.Idle)
                {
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
                    live.StopStatus = SessionStatus.Completed;
                    live.StopCode = "settings_restart";
                    live.NeedsRestartForSettings = false;
                    live.RequeueOnFinish = true;
                    restartLive = live;
                }
                else
                {
                    await SendLiveAsync(live, text, delivery, ct).ConfigureAwait(false);
                }
            }
            else if (row.Status == "queued")
            {
                await AddQueuedMessageAsync(row, text, intoStep, ct).ConfigureAwait(false);
            }
            else if (IsTerminal(row.Status))
            {
                // The folder of a team's agent is merged or removed by now (D38).
                if (intoStep || row.Step_Group is not null)
                {
                    throw StepFinished();
                }

                await RequeueAsync(row, text, ct).ConfigureAwait(false);
                pump = true;
            }
            else
            {
                throw new SessionException("busy", "The session is changing state. Try again in a moment.");
            }
        }
        finally
        {
            gate.Release();
        }

        if (restartLive is not null)
        {
            await DisposeAgentAsync(restartLive).ConfigureAwait(false);
            await WaitFinishedAsync(restartLive, ct).ConfigureAwait(false);
            pump = true;
        }

        if (pump)
        {
            await PumpQueueAsync().ConfigureAwait(false);
        }

        return (await GetAsync(sessionId, ct).ConfigureAwait(false))!;
    }

    private static SessionException StepFinished() => new("step_finished", "That step just finished. Send the message again.");

    /// <summary>What the user sent into the steps of a ticket while they ran, for the chat history.</summary>
    public async Task<IReadOnlyList<StepMessageDto>> ListStepMessagesAsync(string ticketId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<(string SessionId, string Step, string Payload, long At)>(new CommandDefinition(
            """
            SELECT s.id, s.workflow_step, e.payload_json, e.at
            FROM agent_sessions s JOIN session_events e ON e.session_id = s.id
            WHERE s.ticket_id = @ticketId AND s.workflow_step IS NOT NULL AND e.type = 'userMessage'
            ORDER BY e.at, e.seq
            """, new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return [.. rows.Select(r =>
        {
            var payload = JsonElement.Parse(r.Payload);
            return new StepMessageDto(payload.GetProperty("messageId").GetString()!, r.SessionId, r.Step, payload.GetProperty("text").GetString()!, r.At);
        })];
    }

    /// <summary>
    /// Updates the session's model and/or reasoning effort in SQLite and on the live CLI process.
    /// Providers that support in-place switches (Codex <c>turn/start</c>, Claude <c>set_model</c>, Gemini <c>session/set_model</c>)
    /// apply immediately; otherwise the live session restarts cleanly with <c>--resume</c> on the next turn.
    /// </summary>
    public async Task<SessionDto> UpdateSettingsAsync(string sessionId, UpdateSessionSettingsRequest request, CancellationToken ct = default)
    {
        var validatedModel = request.UpdateModel ? ValidateModel(request.Model) : null;
        var validatedEffort = request.UpdateEffort ? ValidateEffort(request.Effort) : null;

        using var gateReference = _gates.Rent(sessionId);

        var gate = gateReference.Value;
        await RequestTiming.WaitForLockAsync(gate, ct).ConfigureAwait(false);
        try
        {
            var row = await ReadRowAsync(sessionId, ct).ConfigureAwait(false)
                      ?? throw new SessionException("not_found", "Session not found.");
            if (!request.UpdateModel && !request.UpdateEffort)
            {
                return await ToDtoAsync(row, ct).ConfigureAwait(false);
            }

            var nextModel = request.UpdateModel ? validatedModel : row.Model;
            var nextEffort = request.UpdateEffort ? validatedEffort : row.Effort;

            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
                "UPDATE agent_sessions SET model = @model, effort = @effort WHERE id = @id", new
                {
                    id = sessionId,
                    model = nextModel,
                    effort = nextEffort,
                }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);

            if (_live.TryGetValue(sessionId, out var live) && !live.Finished)
            {
                var modelChanged = request.UpdateModel && !string.Equals(live.Model, nextModel, StringComparison.Ordinal);
                var effortChanged = request.UpdateEffort && !string.Equals(live.Effort, nextEffort, StringComparison.Ordinal);
                live.Model = nextModel;
                live.Effort = nextEffort;

                if ((modelChanged || effortChanged) && live.Agent is { } agent)
                {
                    if (!live.TurnActive && live.Status == SessionStatus.Idle)
                    {
                        var appliedInPlace = await agent.UpdateSettingsAsync(nextModel, modelChanged, nextEffort, effortChanged, ct).ConfigureAwait(false);
                        if (!appliedInPlace)
                        {
                            live.NeedsRestartForSettings = true;
                        }
                    }
                    else
                    {
                        live.PendingUpdateModel |= modelChanged;
                        live.PendingUpdateEffort |= effortChanged;
                    }
                }

                if (modelChanged || effortChanged)
                {
                    await EmitAsync(live, "settingsChanged", new
                    {
                        model = nextModel,
                        effort = nextEffort,
                    }, persist: true, ct).ConfigureAwait(false);
                    summaryTracker.OnStatusChanged(live.Id, live.ProjectId, live.TicketId, live.Kind, live.Model, live.Effort, live.Mode,
                        live.WorkflowStep, live.Status, null, null);
                }
            }
        }
        finally
        {
            gate.Release();
        }

        return (await GetAsync(sessionId, ct).ConfigureAwait(false))!;
    }

    private async Task ApplyPendingSettingsAsync(Live live, CancellationToken ct)
    {
        if ((!live.PendingUpdateModel && !live.PendingUpdateEffort) || live.Agent is not { } agent || live.Finished || live.StopStatus is not null)
        {
            return;
        }

        var updateModel = live.PendingUpdateModel;
        var updateEffort = live.PendingUpdateEffort;
        live.PendingUpdateModel = false;
        live.PendingUpdateEffort = false;

        var applied = await agent.UpdateSettingsAsync(live.Model, updateModel, live.Effort, updateEffort, ct).ConfigureAwait(false);
        if (!applied)
        {
            live.NeedsRestartForSettings = true;
        }
    }

    private static string? ValidateModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        var trimmed = model.Trim();
        if (trimmed.Length > 128 || trimmed.StartsWith('-') || trimmed.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            throw new SessionException("invalid_model", "The requested model identifier is not valid.");
        }

        return trimmed;
    }

    private static string? ValidateEffort(string? effort)
    {
        if (string.IsNullOrWhiteSpace(effort))
        {
            return null;
        }

        var trimmed = effort.Trim();
        if (!EffortLevels.IsValid(trimmed))
        {
            throw new SessionException("invalid_effort", "Choose a reasoning effort the agent offers (for example low, medium or high).");
        }

        return trimmed;
    }

    private static string? ValidateCliSessionId(string? cliSessionId)
    {
        if (string.IsNullOrWhiteSpace(cliSessionId))
        {
            return null;
        }

        var trimmed = cliSessionId.Trim();
        if (trimmed.Length > 128
            || trimmed.StartsWith('-')
            || !trimmed.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
        {
            throw new SessionException("invalid_session_id", "The CLI session ID to resume is not valid.");
        }

        return trimmed;
    }

    /// <summary>
    /// Updates the session's approval level. A level that asks less than the CLI does applies at once, also in the middle of a turn:
    /// the host answers the CLI's questions, including the one the user is looking at. A level stricter than the CLI's own waits for
    /// the next turn, because the CLI no longer asks. Read-only sessions (Ask / Review) always stay read-only.
    /// </summary>
    public async Task<SessionDto> SetApprovalModeAsync(string sessionId, ApprovalMode mode, bool confirmFullAccess = false, CancellationToken ct = default)
    {
        using var gateReference = _gates.Rent(sessionId);
        var gate = gateReference.Value;
        await RequestTiming.WaitForLockAsync(gate, ct).ConfigureAwait(false);
        try
        {
            var row = await ReadRowAsync(sessionId, ct).ConfigureAwait(false)
                      ?? throw new SessionException("not_found", "Session not found.");
            if (ModeOf(row.Mode) != AgentMode.Write)
            {
                if (mode == ApprovalMode.ReadOnly)
                {
                    return await ToDtoAsync(row, ct).ConfigureAwait(false);
                }

                throw new SessionException("read_only", "Read-only sessions cannot change approval mode.");
            }

            var kind = KindOf(row.Provider_Kind);
            var supported = launcher.CapabilitiesOf(kind).SupportedApprovalModes;
            if (!supported.Contains(mode))
            {
                throw new SessionException("unsupported_approval_mode",
                    $"Approval mode '{ApprovalPreferences.ModeDb(mode)}' is not supported by {row.Provider_Kind}.");
            }

            if (mode == ApprovalMode.FullAccess)
            {
                var confirmed = await approvalPreferences.IsFullAccessConfirmedAsync(row.Project_Id, ct).ConfigureAwait(false);
                if (!confirmed)
                {
                    if (!confirmFullAccess)
                    {
                        throw new SessionException("full_access_confirmation_required",
                            "Confirm the Full access risk dialog before enabling it for this project.");
                    }

                    await approvalPreferences.ConfirmFullAccessAsync(row.Project_Id, kind, ct).ConfigureAwait(false);
                }
            }

            if (_live.TryGetValue(sessionId, out var live) && !live.Finished)
            {
                if (live.Agent is { } agent && !live.TurnActive && live.Status == SessionStatus.Idle)
                {
                    if (live.ApprovalMode != mode || live.PendingApprovalMode is not null)
                    {
                        try
                        {
                            await agent.SetApprovalModeAsync(mode, ct).ConfigureAwait(false);
                        }
                        catch (AgentStartException ex)
                        {
                            throw new SessionException(ex.Code, ex.Message);
                        }

                        live.CliApprovalMode = mode;
                        await UseApprovalModeAsync(live, mode, ct).ConfigureAwait(false);
                    }
                }
                else if (AsksAtLeastAsMuch(live.CliApprovalMode, mode))
                {
                    if (live.ApprovalMode != mode || live.PendingApprovalMode is not null)
                    {
                        await UseApprovalModeAsync(live, mode, ct).ConfigureAwait(false);
                        await AnswerPendingApprovalsByPolicyAsync(live, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    live.PendingApprovalMode = mode == live.ApprovalMode ? null : mode;
                    await EmitAsync(live, "approvalModeChanged", new
                    {
                        approvalMode = ApprovalPreferences.ModeDb(live.ApprovalMode),
                        pendingApprovalMode = live.PendingApprovalMode is { } p ? ApprovalPreferences.ModeDb(p) : null,
                        pending = live.PendingApprovalMode is not null,
                    }, persist: true, ct).ConfigureAwait(false);
                }
            }
            else
            {
                await PersistApprovalModeAsync(sessionId, mode, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }

        return (await GetAsync(sessionId, ct).ConfigureAwait(false))!;
    }

    private async Task<ApprovalMode> ResolveStartApprovalModeAsync(string projectId, string? ticketId, ProviderKind provider, AgentMode mode,
        ApprovalMode? wanted, bool confirmFullAccess, AgentCapabilities caps, CancellationToken ct)
    {
        // D8 / D11 / D15 invariant: Ask and Review sessions always remain strictly read-only regardless of selector.
        if (mode != AgentMode.Write)
        {
            return ApprovalMode.ReadOnly;
        }

        if (wanted is { } requested)
        {
            if (!caps.SupportedApprovalModes.Contains(requested))
            {
                throw new SessionException("unsupported_approval_mode",
                    $"Approval mode '{ApprovalPreferences.ModeDb(requested)}' is not supported by {provider}.");
            }

            if (requested == ApprovalMode.FullAccess)
            {
                var confirmed = await approvalPreferences.IsFullAccessConfirmedAsync(projectId, ct).ConfigureAwait(false);
                if (!confirmed)
                {
                    if (!confirmFullAccess)
                    {
                        throw new SessionException("full_access_confirmation_required",
                            "Confirm the Full access risk dialog before enabling it for this project.");
                    }

                    await approvalPreferences.ConfirmFullAccessAsync(projectId, provider, ct).ConfigureAwait(false);
                }
            }

            return requested;
        }

        var chosen = ticketId is null
            ? await approvalPreferences.GetDefaultAsync(projectId, provider, ct).ConfigureAwait(false)
            : await approvalPreferences.GetForTicketAsync(ticketId, projectId, provider, ct).ConfigureAwait(false);
        return caps.SupportedApprovalModes.Contains(chosen) ? chosen : ApprovalMode.Ask;
    }

    /// <summary>
    /// D15: the user picks one level for the whole ticket. It is saved for the ticket's later write steps and chats, and every write
    /// session that is open now switches too.
    /// </summary>
    public async Task<TicketApprovalModeDto> SetTicketApprovalModeAsync(string ticketId, ProviderKind provider, ApprovalMode mode, bool confirmFullAccess,
        CancellationToken ct = default)
    {
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false)
                     ?? throw new SessionException("not_found", "Ticket not found.");
        await approvalPreferences.SetForTicketAsync(ticket.Id, ticket.ProjectId, provider, mode, confirmFullAccess, ct).ConfigureAwait(false);
        SessionException? problem = null;
        foreach (var session in await ListForTicketAsync(ticket.Id, ct).ConfigureAwait(false))
        {
            if (session.Mode != AgentMode.Write || !ActiveStatuses.Contains(StatusDb(session.Status))
                || !launcher.CapabilitiesOf(session.Provider).SupportedApprovalModes.Contains(mode))
            {
                continue;
            }

            try
            {
                await SetApprovalModeAsync(session.Id, mode, confirmFullAccess, ct).ConfigureAwait(false);
            }
            catch (SessionException ex)
            {
                // One agent of a team that just ended must not keep the others on the old level.
                problem ??= ex;
            }
        }

        return problem is null ? new TicketApprovalModeDto(mode) : throw problem;
    }

    /// <summary>True when a CLI running with <paramref name="cli"/> still asks the host about everything <paramref name="wanted"/> would ask.</summary>
    private static bool AsksAtLeastAsMuch(ApprovalMode cli, ApprovalMode wanted) =>
        wanted != ApprovalMode.ReadOnly && Freedom(cli) <= Freedom(wanted);

    private static int Freedom(ApprovalMode mode) => mode switch
    {
        ApprovalMode.FullAccess => 3,
        ApprovalMode.AutoEdits => 2,
        ApprovalMode.Ask => 1,
        _ => 0,
    };

    private async Task UseApprovalModeAsync(Live live, ApprovalMode mode, CancellationToken ct)
    {
        await PersistApprovalModeAsync(live.Id, mode, ct).ConfigureAwait(false);
        live.ApprovalMode = mode;
        live.PendingApprovalMode = null;
        await EmitAsync(live, "approvalModeChanged", new
        {
            approvalMode = ApprovalPreferences.ModeDb(mode),
            pendingApprovalMode = (string?)null,
            pending = false,
        }, persist: true, ct).ConfigureAwait(false);
    }

    /// <summary>Answers the questions already on screen with the level that was just chosen; what it does not settle stays open.</summary>
    private async Task AnswerPendingApprovalsByPolicyAsync(Live live, CancellationToken ct)
    {
        if (live.Agent is not { } agent || live.PendingApproval is null)
        {
            return;
        }

        List<(string RequestId, string? Tool, string Payload)> pending;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            pending = [.. await c.QueryAsync<(string RequestId, string? Tool, string Payload)>(new CommandDefinition(
                "SELECT request_id, tool_name, payload_json FROM approval_requests WHERE session_id = @id AND status = 'pending' ORDER BY created_at, id", new
                {
                    id = live.Id,
                }, cancellationToken: ct)).ConfigureAwait(false)];
        }

        var context = await PolicyContextAsync(live, ct).ConfigureAwait(false);
        var open = pending.Count;
        foreach (var (requestId, tool, payload) in pending)
        {
            var policy = PermissionPolicy.Evaluate(tool, JsonNode.Parse(payload), context);
            if (policy.Verdict == PolicyVerdict.Ask)
            {
                continue;
            }

            var allow = policy.Verdict == PolicyVerdict.Allow;
            try
            {
                await agent.ResolveApprovalAsync(requestId, allow ? ApprovalDecision.Allow : ApprovalDecision.Deny,
                    allow ? null : "KanbanShift permission policy: " + policy.Reason, ct).ConfigureAwait(false);
            }
            catch (AgentStartException ex)
            {
                log.LogWarning("Could not answer a permission request of session {Session}: {Message}", live.Id, ex.Message);
                continue;
            }

            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE approval_requests SET status = @status, decided_by = 'policy', policy_reason = @reason, resolved_at = @now
                WHERE session_id = @id AND request_id = @requestId AND status = 'pending'
                """, new
                {
                    id = live.Id,
                    requestId,
                    status = allow ? "allowed" : "denied",
                    reason = policy.Reason,
                    now = Now(),
                }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
            open--;
            live.AskedCalls.Remove(requestId);
            await EmitAsync(live, "approvalResolved", new
            {
                requestId,
                decision = allow ? "allow" : "deny",
                scope = (string?)null,
                decidedBy = "policy",
            }, persist: true, ct).ConfigureAwait(false);
            summaryTracker.OnApprovalResolved(live.Id, live.ProjectId, live.TicketId, live.Kind, live.Model, live.Effort, live.Mode, live.WorkflowStep, allow);
        }

        if (open > 0)
        {
            return;
        }

        live.PendingApproval = null;
        await SetLiveStatusAsync(live, live.TurnActive ? SessionStatus.Running : SessionStatus.Idle, null, null, ct).ConfigureAwait(false);
    }

    private Task<int> PersistApprovalModeAsync(string sessionId, ApprovalMode mode, CancellationToken ct) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE agent_sessions SET approval_mode = @mode WHERE id = @id", new
            {
                id = sessionId,
                mode = ApprovalPreferences.ModeDb(mode),
            }, tx, cancellationToken: ct)), ct);

    private async Task<bool> ApplyPendingApprovalModeAsync(Live live, CancellationToken ct)
    {
        if (live.Mode != AgentMode.Write || live.Agent is not { } agent || live.Finished || live.StopStatus is not null)
        {
            return true;
        }

        var pending = live.PendingApprovalMode ?? live.ApprovalMode;
        if (live.CliApprovalMode == pending && live.ApprovalMode == pending)
        {
            live.PendingApprovalMode = null;
            return true;
        }

        try
        {
            if (live.CliApprovalMode != pending)
            {
                await agent.SetApprovalModeAsync(pending, ct).ConfigureAwait(false);
                live.CliApprovalMode = pending;
            }

            if (live.ApprovalMode != pending || live.PendingApprovalMode is not null)
            {
                await UseApprovalModeAsync(live, pending, ct).ConfigureAwait(false);
            }

            return true;
        }
        catch (AgentStartException ex)
        {
            log.LogWarning("Session {Session}: could not apply pending approval mode {Mode}: {Message}", live.Id, pending, ex.Message);
            await EmitAsync(live, "error", new
            {
                code = ex.Code,
                message = redactor.Redact(ex.Message),
            }, persist: true, ct).ConfigureAwait(false);
            return false;
        }
    }

    public async Task InterruptAsync(string sessionId, CancellationToken ct = default)
    {
        using var gateReference = _gates.Rent(sessionId);
        var gate = gateReference.Value;
        await RequestTiming.WaitForLockAsync(gate, ct).ConfigureAwait(false);
        try
        {
            if (_live.TryGetValue(sessionId, out var live) && live.Agent is { } agent && live.TurnActive)
            {
                await agent.InterruptAsync(ct).ConfigureAwait(false);
            }
        }
        catch (AgentStartException ex)
        {
            throw new SessionException(ex.Code, ex.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    public Task<SessionDto> StopAsync(string sessionId, CancellationToken ct = default) =>
        EndAsync(sessionId, SessionStatus.Cancelled, "stopped_by_user", ct);

    public async Task<SessionDto> EndAsync(string sessionId, SessionStatus status, string code, CancellationToken ct = default)
    {
        if (status is not (SessionStatus.Cancelled or SessionStatus.Completed or SessionStatus.Interrupted))
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "A session can only end as completed, cancelled or interrupted.");
        }

        Live? stopping = null;
        var neverRan = false;
        using var gateReference = _gates.Rent(sessionId);
        var gate = gateReference.Value;
        await RequestTiming.WaitForLockAsync(gate, ct).ConfigureAwait(false);
        try
        {
            var row = await ReadRowAsync(sessionId, ct).ConfigureAwait(false) ?? throw new SessionException("not_found", "Session not found.");
            if (_live.TryGetValue(sessionId, out var live) && !live.Finished)
            {
                if (live.StopStatus != SessionStatus.Failed)
                {
                    live.StopStatus = status;
                    live.StopCode = code;
                }

                stopping = live;
            }
            else if (row.Status == "queued")
            {
                await SetRowStatusAsync(row, StatusDb(status), code, null, ended: true, ct).ConfigureAwait(false);
                neverRan = true;
            }
        }
        finally
        {
            gate.Release();
        }

        if (neverRan)
        {
            // A team can hand its lease to a session that still waits for a slot (D38).
            await leases.ReleaseAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
        }

        if (stopping is not null)
        {
            await DisposeAgentAsync(stopping).ConfigureAwait(false);
            await WaitFinishedAsync(stopping, ct).ConfigureAwait(false);
        }

        return (await GetAsync(sessionId, ct).ConfigureAwait(false))!;
    }

    public async Task<SessionDto> ResolveApprovalAsync(string sessionId, string requestId, ApprovalDecision decision, ApprovalScope scope = ApprovalScope.Once,
        CancellationToken ct = default)
    {
        if (decision is not (ApprovalDecision.Allow or ApprovalDecision.Deny))
        {
            throw new SessionException("invalid_decision", "Choose either allow or deny.");
        }

        if (scope is not (ApprovalScope.Once or ApprovalScope.Ticket or ApprovalScope.Project))
        {
            throw new SessionException("invalid_scope", "Choose a valid approval scope (once, ticket, or project).");
        }

        var allow = decision == ApprovalDecision.Allow;
        if (!allow)
        {
            scope = ApprovalScope.Once;
        }

        using var gateReference = _gates.Rent(sessionId);

        var gate = gateReference.Value;
        await RequestTiming.WaitForLockAsync(gate, ct).ConfigureAwait(false);
        try
        {
            if (!_live.TryGetValue(sessionId, out var live) || live.Agent is not { } agent || live.Finished)
            {
                throw new SessionException("not_running", "The session is not running anymore.");
            }

            if (live.Pausing)
            {
                throw new SessionException("pausing", "The workflow stops for your chat, so no new tool starts.");
            }

            (string? Tool, string Payload)? pendingRow;
            await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
            {
                pendingRow = await c.QuerySingleOrDefaultAsync<(string? Tool, string Payload)?>(new CommandDefinition(
                    "SELECT tool_name, payload_json FROM approval_requests WHERE session_id = @sessionId AND request_id = @requestId AND status = 'pending'", new
                    {
                        sessionId,
                        requestId,
                    }, cancellationToken: ct)).ConfigureAwait(false);
            }

            if (pendingRow is null)
            {
                throw new SessionException("unknown_approval", "That approval request is no longer pending.");
            }

            (PermissionRuleKind Kind, List<string> Patterns)? rulesToStore = null;
            if (scope != ApprovalScope.Once)
            {
                rulesToStore = await PrepareRememberAsync(live, pendingRow.Value.Tool, pendingRow.Value.Payload, scope, ct).ConfigureAwait(false);
            }

            // Deliver the decision to the provider BEFORE finalizing SQLite so validation or transport errors leave the approval pending for retry.
            // Codex can also remember for its own session (acceptForSession); the stored rule covers later sessions.
            var agentDecision = !allow ? ApprovalDecision.Deny : scope == ApprovalScope.Once ? ApprovalDecision.Allow : ApprovalDecision.AllowForSession;
            try
            {
                await agent.ResolveApprovalAsync(requestId, agentDecision, null, ct).ConfigureAwait(false);
            }
            catch (AgentStartException ex)
            {
                throw new SessionException(ex.Code, ex.Message);
            }

            var updated = await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE approval_requests SET status = @status, decided_by = 'user', decision_scope = @scope, resolved_at = @now
                WHERE session_id = @sessionId AND request_id = @requestId AND status = 'pending'
                """, new
                {
                    sessionId,
                    requestId,
                    status = allow ? "allowed" : "denied",
                    scope = allow ? ScopeDb(scope) : null,
                    now = Now(),
                }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
            if (updated == 0)
            {
                throw new SessionException("unknown_approval", "That approval request is no longer pending.");
            }

            if (rulesToStore is { } toStore)
            {
                foreach (var pattern in toStore.Patterns)
                {
                    await permissionRules.AddAsync(live.ProjectId, scope == ApprovalScope.Ticket ? live.TicketId : null, toStore.Kind, pattern,
                        PermissionRuleDecision.Allow, "approval", ct).ConfigureAwait(false);
                }
            }

            live.PendingApproval = null;
            live.AskedCalls.Remove(requestId);
            await EmitAsync(live, "approvalResolved", new
            {
                requestId,
                decision = allow ? "allow" : "deny",
                scope = allow ? ScopeDb(scope) : null,
                decidedBy = "user",
            }, persist: true, ct).ConfigureAwait(false);
            summaryTracker.OnApprovalResolved(live.Id, live.ProjectId, live.TicketId, live.Kind, live.Model, live.Effort, live.Mode, live.WorkflowStep, allow);
            await SetLiveStatusAsync(live, live.TurnActive ? SessionStatus.Running : SessionStatus.Idle, null, null, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        return (await GetAsync(sessionId, ct).ConfigureAwait(false))!;
    }

    /// <summary>Returns currently queued user follow-up messages for <paramref name="sessionId"/> in dispatch order, or null if not found.</summary>
    public async Task<IReadOnlyList<QueuedSessionMessageDto>?> ListQueuedMessagesAsync(string sessionId, CancellationToken ct = default)
    {
        using var gateReference = _gates.Rent(sessionId);
        var gate = gateReference.Value;
        await RequestTiming.WaitForLockAsync(gate, ct).ConfigureAwait(false);
        try
        {
            var row = await ReadRowAsync(sessionId, ct).ConfigureAwait(false);
            if (row is null)
            {
                return null;
            }

            if (row.Workflow_Step is not null)
            {
                return [];
            }

            await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
            var queued = await c.QueryAsync<MessageRow>(new CommandDefinition(
                """
                SELECT id, seq_first, seq_last, role, content, status, created_at, completed_at
                FROM session_messages
                WHERE session_id = @sessionId AND role = 'user' AND status = 'queued' AND seq_first > 1
                ORDER BY seq_first, created_at
                """, new
                {
                    sessionId,
                }, cancellationToken: ct)).ConfigureAwait(false);
            return [.. queued.Select(m => new QueuedSessionMessageDto(m.Id, m.Seq_First, redactor.Redact(m.Content), m.Created_At))];
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Cancels a queued user follow-up message before dispatch and returns its text so the UI can restore it into the composer.
    /// Serialized under the session gate so a message cannot be simultaneously cancelled and dispatched.
    /// </summary>
    public async Task<CancelledQueuedMessageDto> CancelQueuedMessageAsync(string sessionId, string messageId, CancellationToken ct = default)
    {
        using var gateReference = _gates.Rent(sessionId);
        var gate = gateReference.Value;
        await RequestTiming.WaitForLockAsync(gate, ct).ConfigureAwait(false);
        try
        {
            var row = await ReadRowAsync(sessionId, ct).ConfigureAwait(false)
                      ?? throw new SessionException("not_found", "Session not found.");

            var cancelledText = await db.WriteAsync(async (c, tx) =>
            {
                var target = await c.QueryFirstOrDefaultAsync<MessageRow>(new CommandDefinition(
                    """
                    SELECT id, seq_first, seq_last, role, content, status, created_at, completed_at
                    FROM session_messages
                    WHERE id = @messageId AND session_id = @sessionId AND role = 'user'
                    """, new
                    {
                        messageId,
                        sessionId,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                if (target is null)
                {
                    throw new SessionException("not_found", "Queued message not found.");
                }

                if (!string.Equals(target.Status, "queued", StringComparison.Ordinal))
                {
                    throw new SessionException("already_dispatched", "That message has already been sent and can no longer be cancelled.");
                }

                if (row.Workflow_Step is not null || target.Seq_First <= 1)
                {
                    throw new SessionException("not_cancellable", "The opening prompt or workflow step prompt cannot be cancelled; stop the session instead.");
                }

                var deleted = await c.ExecuteAsync(new CommandDefinition(
                    "DELETE FROM session_messages WHERE id = @messageId AND session_id = @sessionId AND status = 'queued'", new
                    {
                        messageId,
                        sessionId,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                if (deleted != 1)
                {
                    throw new SessionException("already_dispatched", "That message has already been sent and can no longer be cancelled.");
                }

                return redactor.Redact(target.Content);
            }, ct).ConfigureAwait(false);

            if (_live.TryGetValue(sessionId, out var live) && !live.Finished)
            {
                await EmitAsync(live, "userMessageCancelled", new
                {
                    messageId,
                }, persist: false, ct).ConfigureAwait(false);

                if (live.WaitingForLease && !await HasQueuedMessagesAsync(sessionId).ConfigureAwait(false))
                {
                    await DispatchNextAsync(live, ct).ConfigureAwait(false);
                }
            }

            return new CancelledQueuedMessageDto(messageId, cancelledText);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>D17 "Run next": move a queued session to the front of the queue. Limits and leases still apply.</summary>
    public async Task<SessionDto> RunNextAsync(string sessionId, CancellationToken ct = default)
    {
        var moved = await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            UPDATE agent_sessions SET queued_at = (SELECT MIN(queued_at) FROM agent_sessions WHERE status = 'queued') - 1
            WHERE id = @sessionId AND status = 'queued'
            """, new
            {
                sessionId,
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
        if (moved == 0)
        {
            throw new SessionException("not_queued", "Only a queued session can be moved to the front.");
        }

        _ = Task.Run(PumpQueueAsync, CancellationToken.None);
        return (await GetAsync(sessionId, ct).ConfigureAwait(false))!;
    }

    /// <summary>"Allow for this ticket / project": computes and validates every rule pattern before consuming an approval.</summary>
    private async Task<(PermissionRuleKind Kind, List<string> Patterns)> PrepareRememberAsync(Live live, string? tool, string payload, ApprovalScope scope,
        CancellationToken ct)
    {
        if (scope is not (ApprovalScope.Ticket or ApprovalScope.Project))
        {
            throw new SessionException("invalid_scope", "Choose either ticket or project scope to remember a rule.");
        }

        if (scope == ApprovalScope.Ticket && live.TicketId is null)
        {
            throw new SessionException("invalid_scope", "This session has no ticket; allow it once or for the project.");
        }

        var context = await PolicyContextAsync(live, ct).ConfigureAwait(false);
        var patterns = PermissionPolicy.RulePatterns(tool, JsonNode.Parse(payload), context);
        var kind = PermissionPolicy.IsShellTool(tool) ? PermissionRuleKind.Command : PermissionRuleKind.Tool;
        var validated = new List<string>(patterns.Count);
        foreach (var pattern in patterns)
        {
            validated.Add(PermissionRules.Validate(kind, pattern));
        }

        return (kind, validated);
    }

    private static string ScopeDb(ApprovalScope scope) => scope switch
    {
        ApprovalScope.Once => "once",
        ApprovalScope.Ticket => "ticket",
        ApprovalScope.Project => "project",
        _ => throw new SessionException("invalid_scope", "Choose a valid approval scope (once, ticket, or project)."),
    };
}
