using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Realtime;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.McpProxy.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Sessions;

public sealed class SessionOptions
{
    /// <summary>D17: global limit of concurrently running agent processes.</summary>
    public int MaxConcurrent { get; set; } = 3;

    /// <summary>An idle process is stopped after this long; the next message resumes the CLI session.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Plan §10: in-memory events per session for <c>afterSeq</c> replay.</summary>
    public int RingCapacity { get; set; } = 2000;

    /// <summary>Plan §10: partial assistant text is written at most this often (or every 4 KB).</summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Subscription policy §3: running sessions per provider on a Subscription profile (API key profiles only use <see cref="MaxConcurrent"/>).</summary>
    public int MaxPerSubscriptionProvider { get; set; } = 1;
}

/// <summary>
/// Session lifecycle, queue and event pipeline (plan §9, §10): agent events get a per-session <c>seq</c>, are redacted,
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
    SecretRedactor redactor,
    SessionOptions options,
    PermissionRules permissionRules,
    ApprovalPreferences approvalPreferences,
    WorkspaceLeases leases,
    IEnumerable<IApprovedCommandSource> approvedCommandSources,
    TimeProvider time,
    ILogger<SessionManager> log) : ISessions, IHostedService, IDisposable
{
    private const int FlushBytes = 4096;
    private const int ToolOutputLimit = 4000;
    private const int MaxMessageLength = 100_000;
    private static readonly string[] ActiveStatuses = ["queued", "starting", "running", "awaitingApproval", "idle"];

    private readonly ConcurrentDictionary<string, Live> _live = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();
    private readonly SemaphoreSlim _slotLock = new(1, 1);
    private volatile bool _stopping;

    private sealed class Live(string id, string projectId, string? ticketId, ProviderKind kind, int ringCapacity)
    {
        public string Id { get; } = id;
        public string ProjectId { get; } = projectId;
        public string? TicketId { get; } = ticketId;
        public ProviderKind Kind { get; } = kind;
        public bool Subscription { get; init; }

        /// <summary>The ticket workspace: writes inside it are allowed, outside denied (D15).</summary>
        public string Workspace { get; init; } = string.Empty;
        public AgentMode Mode { get; init; }
        public ApprovalMode ApprovalMode { get; set; } = ApprovalMode.Ask;
        public ApprovalMode? PendingApprovalMode { get; set; }
        public int RingCapacity { get; } = ringCapacity;
        public Queue<SessionEventDto> Ring { get; } = new();
        public CancellationTokenSource Life { get; } = new();
        public IAgentSession? Agent { get; set; }
        public long Seq { get; set; }

        /// <summary>Last seq before this process run; later events are in <see cref="Ring"/> until it overflows.</summary>
        public long BaseSeq { get; init; }
        public SessionStatus Status { get; set; } = SessionStatus.Starting;
        public bool TurnActive { get; set; }
        public SessionStatus? StopStatus { get; set; }
        public string? StopCode { get; set; }
        public string? StopDetail { get; set; }
        public bool Finished { get; set; }

        /// <summary>Completes after the end of the session is recorded (not when <see cref="Finished"/> is first set).</summary>
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? PartialId { get; set; }
        public long PartialSeqFirst { get; set; }
        public long PartialCreatedAt { get; set; }
        public StringBuilder Partial { get; } = new();
        public int FlushedLength { get; set; } = -1;
        public ITimer? IdleTimer { get; set; }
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
        string Approval_Mode);

    private sealed record MessageRow(string Id, long Seq_First, long Seq_Last, string Role, string Content, string Status, long Created_At, long? Completed_At);

    private sealed record EventRow(long Seq, string Type, string Payload_Json, long At);

    private const string SessionColumns =
        "id, project_id, ticket_id, provider_kind, profile_id, model, mode, workspace_path, system_prompt, output_schema, cli_session_id, status, " +
        "status_code, status_detail, last_seq, usage_json, created_at, queued_at, started_at, ended_at, approval_mode";

    // ================================================================ hosted service

    /// <summary>D9 crash recovery: nothing resumes on its own; running work becomes Interrupted, partial text stays partial.</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // D17: leases of the previous (dead) process are void; a released lease may unblock a queued write session.
        await leases.RecoverAsync(cancellationToken).ConfigureAwait(false);
        leases.Released += () => _ = Task.Run(PumpQueueAsync);
        var now = Now();
        var recovered = await db.WriteAsync(async (c, tx) =>
        {
            var n = await c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE agent_sessions SET status = 'interrupted', status_code = 'app_restarted',
                    status_detail = 'KanbanShift stopped while this session was active. Send a message to continue.', ended_at = @now
                WHERE status IN ('queued', 'starting', 'running', 'awaitingApproval', 'idle')
                """, new
                {
                    now,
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

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // No new launches; every live session records its end before the database goes away.
        _stopping = true;
        var stops = _live.Values.Select(async live =>
        {
            live.StopStatus ??= SessionStatus.Interrupted;
            live.StopCode ??= "app_stopped";
            live.StopDetail ??= "KanbanShift was closed while the agent was working. Send a message to continue.";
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
        _slotLock.Dispose();
        foreach (var gate in _gates.Values)
        {
            gate.Dispose();
        }

        foreach (var live in _live.Values)
        {
            live.Life.Dispose();
        }
    }

    // ================================================================ facade

    public async Task<SessionDto> StartAsync(StartSessionRequest request, CancellationToken ct = default)
    {
        var caps = launcher.CapabilitiesOf(request.Provider);
        if (caps.BlockedReason is { } reason)
        {
            throw new SessionException("provider_blocked", reason);
        }

        if (request.Mode == AgentMode.Write && !caps.ApprovalRequests)
        {
            throw new SessionException("provider_blocked", AgentCapabilities.NoHostApproval);
        }

        if (request.Mode == AgentMode.Review && !caps.ReadOnly)
        {
            throw new SessionException("provider_blocked", "The CLI cannot enforce read-only mode.");
        }

        var text = ValidateText(request.Text);
        var ticket = await tickets.GetAsync(request.TicketId, ct).ConfigureAwait(false)
                     ?? throw new SessionException("not_found", "Ticket not found.");
        var workspace = request.WorkspacePath;
        if (workspace is null)
        {
            var project = await projects.GetAsync(ticket.ProjectId, ct).ConfigureAwait(false)
                          ?? throw new SessionException("not_found", "The ticket's project no longer exists.");
            workspace = project.RepoPath;
        }

        var prompt = request.SystemPrompt ?? DefaultBrief(ticket);
        var approvalMode = await ResolveStartApprovalModeAsync(ticket.ProjectId, request, caps, ct).ConfigureAwait(false);
        var id = Ulid.NewUlid(time.GetUtcNow());
        var now = Now();
        try
        {
            await db.WriteAsync(async (c, tx) =>
            {
                var busy = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                    "SELECT id FROM agent_sessions WHERE ticket_id = @ticket AND status IN @active LIMIT 1", new
                    {
                        ticket = ticket.Id,
                        active = ActiveStatuses,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                if (busy is not null)
                {
                    throw new SessionException("ticket_busy", "This ticket already has an active agent session. Continue it or stop it first.");
                }

                await c.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO agent_sessions(id, project_id, ticket_id, provider_kind, profile_id, model, mode, approval_mode, workspace_path, system_prompt,
                                               output_schema, status, last_seq, created_at, queued_at)
                    VALUES (@id, @project, @ticket, @kind, @profile, @model, @mode, @approvalMode, @workspace, @prompt, @schema, 'queued', 1, @now, @now)
                    """, new
                    {
                        id,
                        project = ticket.ProjectId,
                        ticket = ticket.Id,
                        kind = KindDb(request.Provider),
                        profile = request.ProfileId,
                        model = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim(),
                        mode = ModeDb(request.Mode),
                        approvalMode = ApprovalPreferences.ModeDb(approvalMode),
                        workspace,
                        prompt,
                        schema = request.OutputJsonSchema,
                        now,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                await InsertMessageAsync(c, tx, Ulid.NewUlid(time.GetUtcNow()), id, 1, "user", text, "queued", now, ct).ConfigureAwait(false);
                await AppendChangedAsync(c, tx, id, ticket.ProjectId, ticket.Id, "queued", null, ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            throw new SessionException("invalid", "The session request is not valid.");
        }

        outbox.Notify();
        await PumpQueueAsync().ConfigureAwait(false);
        return (await GetAsync(id, ct).ConfigureAwait(false))!;
    }

    public async Task<SessionDto?> GetAsync(string sessionId, CancellationToken ct = default)
    {
        var row = await ReadRowAsync(sessionId, ct).ConfigureAwait(false);
        return row is null ? null : await ToDtoAsync(row, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SessionDto>> ListForTicketAsync(string ticketId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<SessionRow>(new CommandDefinition(
            $"SELECT {SessionColumns} FROM agent_sessions WHERE ticket_id = @ticketId ORDER BY created_at DESC, id DESC", new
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
        var gate = Gate(sessionId);
        await gate.WaitAsync(ct).ConfigureAwait(false);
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
                .Select(m => new SessionMessageDto(m.Id, m.Seq_First, m.Seq_Last, m.Role, m.Content, m.Status, m.Created_At, m.Completed_At))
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
                    // The in-memory text is newer than the last flush.
                    var partial = new SessionMessageDto(partialId, live.PartialSeqFirst, live.Seq, "assistant", live.Partial.ToString(), "partial",
                        live.PartialCreatedAt, null);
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

    public async Task<SessionDto> SendAsync(string sessionId, string text, MessageDelivery delivery, CancellationToken ct = default)
    {
        text = ValidateText(text);
        var pump = false;
        var gate = Gate(sessionId);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var row = await ReadRowAsync(sessionId, ct).ConfigureAwait(false) ?? throw new SessionException("not_found", "Session not found.");
            if (_live.TryGetValue(sessionId, out var live) && !live.Finished)
            {
                await SendLiveAsync(live, text, delivery, ct).ConfigureAwait(false);
            }
            else if (row.Status == "queued")
            {
                await AddQueuedMessageAsync(row, text, ct).ConfigureAwait(false);
            }
            else if (IsTerminal(row.Status))
            {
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

        if (pump)
        {
            await PumpQueueAsync().ConfigureAwait(false);
        }

        return (await GetAsync(sessionId, ct).ConfigureAwait(false))!;
    }

    /// <summary>
    /// Updates the session's approval level. When a turn is active, the change is queued for the next turn without
    /// restarting or interrupting the running turn; when idle, it is applied immediately to the running CLI.
    /// Read-only sessions (Ask / Review) always stay read-only.
    /// </summary>
    public async Task<SessionDto> SetApprovalModeAsync(string sessionId, ApprovalMode mode, bool confirmFullAccess = false, CancellationToken ct = default)
    {
        var gate = Gate(sessionId);
        await gate.WaitAsync(ct).ConfigureAwait(false);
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

            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
                "UPDATE agent_sessions SET approval_mode = @mode WHERE id = @id", new
                {
                    id = sessionId,
                    mode = ApprovalPreferences.ModeDb(mode),
                }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);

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

                        live.ApprovalMode = mode;
                        live.PendingApprovalMode = null;
                        await EmitAsync(live, "approvalModeChanged", new
                        {
                            approvalMode = ApprovalPreferences.ModeDb(mode),
                            pendingApprovalMode = (string?)null,
                            pending = false,
                        }, persist: true, ct).ConfigureAwait(false);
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
        }
        finally
        {
            gate.Release();
        }

        return (await GetAsync(sessionId, ct).ConfigureAwait(false))!;
    }

    private async Task<ApprovalMode> ResolveStartApprovalModeAsync(string projectId, StartSessionRequest request, AgentCapabilities caps, CancellationToken ct)
    {
        // D8 / D11 / D15 invariant: Ask and Review sessions always remain strictly read-only regardless of selector.
        if (request.Mode != AgentMode.Write)
        {
            return ApprovalMode.ReadOnly;
        }

        if (request.ApprovalMode is { } requested)
        {
            if (!caps.SupportedApprovalModes.Contains(requested))
            {
                throw new SessionException("unsupported_approval_mode",
                    $"Approval mode '{ApprovalPreferences.ModeDb(requested)}' is not supported by {request.Provider}.");
            }

            if (requested == ApprovalMode.FullAccess)
            {
                var confirmed = await approvalPreferences.IsFullAccessConfirmedAsync(projectId, ct).ConfigureAwait(false);
                if (!confirmed)
                {
                    if (!request.ConfirmFullAccess)
                    {
                        throw new SessionException("full_access_confirmation_required",
                            "Confirm the Full access risk dialog before enabling it for this project.");
                    }

                    await approvalPreferences.ConfirmFullAccessAsync(projectId, request.Provider, ct).ConfigureAwait(false);
                }
            }

            return requested;
        }

        var projectDefault = await approvalPreferences.GetDefaultAsync(projectId, request.Provider, ct).ConfigureAwait(false);
        return caps.SupportedApprovalModes.Contains(projectDefault) ? projectDefault : ApprovalMode.Ask;
    }

    private async Task ApplyPendingApprovalModeAsync(Live live, CancellationToken ct)
    {
        if (live.Mode != AgentMode.Write || live.PendingApprovalMode is not { } pending || live.Agent is not { } agent
            || live.Finished || live.StopStatus is not null)
        {
            return;
        }

        live.PendingApprovalMode = null;
        if (live.ApprovalMode == pending)
        {
            return;
        }

        try
        {
            await agent.SetApprovalModeAsync(pending, ct).ConfigureAwait(false);
            live.ApprovalMode = pending;
            await EmitAsync(live, "approvalModeChanged", new
            {
                approvalMode = ApprovalPreferences.ModeDb(pending),
                pendingApprovalMode = (string?)null,
                pending = false,
            }, persist: true, ct).ConfigureAwait(false);
        }
        catch (AgentStartException ex)
        {
            log.LogWarning("Session {Session}: could not apply pending approval mode {Mode}: {Message}", live.Id, pending, ex.Message);
            await EmitAsync(live, "error", new
            {
                code = ex.Code,
                message = redactor.Redact(ex.Message),
            }, persist: true, ct).ConfigureAwait(false);
        }
    }

    public async Task InterruptAsync(string sessionId, CancellationToken ct = default)
    {
        var gate = Gate(sessionId);
        await gate.WaitAsync(ct).ConfigureAwait(false);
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
        var gate = Gate(sessionId);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var row = await ReadRowAsync(sessionId, ct).ConfigureAwait(false) ?? throw new SessionException("not_found", "Session not found.");
            if (_live.TryGetValue(sessionId, out var live) && !live.Finished)
            {
                live.StopStatus = status;
                live.StopCode = code;
                stopping = live;
            }
            else if (row.Status == "queued")
            {
                await SetRowStatusAsync(row, StatusDb(status), code, null, ended: true, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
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
        var allow = decision != ApprovalDecision.Deny;
        if (!allow)
        {
            scope = ApprovalScope.Once;
        }

        var gate = Gate(sessionId);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_live.TryGetValue(sessionId, out var live) || live.Agent is not { } agent || live.Finished)
            {
                throw new SessionException("not_running", "The session is not running anymore.");
            }

            var pending = await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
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
            if (pending == 0)
            {
                throw new SessionException("unknown_approval", "That approval request is no longer pending.");
            }

            if (scope != ApprovalScope.Once)
            {
                await RememberAsync(live, sessionId, requestId, scope, ct).ConfigureAwait(false);
            }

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

            await EmitAsync(live, "approvalResolved", new
            {
                requestId,
                decision = allow ? "allow" : "deny",
                scope = allow ? ScopeDb(scope) : null,
                decidedBy = "user",
            }, persist: true, ct).ConfigureAwait(false);
            await SetLiveStatusAsync(live, live.TurnActive ? SessionStatus.Running : SessionStatus.Idle, null, null, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        return (await GetAsync(sessionId, ct).ConfigureAwait(false))!;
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

    /// <summary>"Allow for this ticket / project": store a rule per command segment (or the tool name) of the request.</summary>
    private async Task RememberAsync(Live live, string sessionId, string requestId, ApprovalScope scope, CancellationToken ct)
    {
        if (scope == ApprovalScope.Ticket && live.TicketId is null)
        {
            throw new SessionException("invalid_scope", "This session has no ticket; allow it once or for the project.");
        }

        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var row = await c.QuerySingleAsync<(string? Tool, string Payload)>(new CommandDefinition(
            "SELECT tool_name, payload_json FROM approval_requests WHERE session_id = @sessionId AND request_id = @requestId", new
            {
                sessionId,
                requestId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        var context = await PolicyContextAsync(live, ct).ConfigureAwait(false);
        var patterns = PermissionPolicy.RulePatterns(row.Tool, JsonNode.Parse(row.Payload), context);
        var kind = PermissionPolicy.IsShellTool(row.Tool) ? PermissionRuleKind.Command : PermissionRuleKind.Tool;
        foreach (var pattern in patterns)
        {
            await permissionRules.AddAsync(live.ProjectId, scope == ApprovalScope.Ticket ? live.TicketId : null, kind, pattern,
                PermissionRuleDecision.Allow, "approval", ct).ConfigureAwait(false);
        }
    }

    private static string ScopeDb(ApprovalScope scope) => scope switch
    {
        ApprovalScope.Ticket => "ticket",
        ApprovalScope.Project => "project",
        _ => "once",
    };

    // ================================================================ queue & launch

    private async Task PumpQueueAsync()
    {
        if (_stopping)
        {
            return;
        }

        await _slotLock.WaitAsync().ConfigureAwait(false);
        try
        {
            while (!_stopping)
            {
                if (_live.Count >= options.MaxConcurrent)
                {
                    await MarkAllQueuedAsync(SessionQueueCodes.ConcurrencyLimit).ConfigureAwait(false);
                    return;
                }

                List<SessionRow> queued;
                await using (var c = await db.OpenReadAsync().ConfigureAwait(false))
                {
                    queued = [.. await c.QueryAsync<SessionRow>(new CommandDefinition(
                        $"SELECT {SessionColumns} FROM agent_sessions WHERE status = 'queued' ORDER BY queued_at, id LIMIT 50")).ConfigureAwait(false)];
                }

                if (queued.Count == 0)
                {
                    return;
                }

                // FIFO, except that a session whose subscription provider is already at its limit waits without blocking the others.
                var statuses = await providers.ListAsync().ConfigureAwait(false);
                SessionRow? next = null;
                var subscription = false;
                foreach (var candidate in queued)
                {
                    var kind = KindOf(candidate.Provider_Kind);
                    var isSubscription = IsSubscription(statuses, kind, candidate.Profile_Id);
                    if (isSubscription && _live.Values.Count(l => !l.Finished && l.Kind == kind && l.Subscription) >= options.MaxPerSubscriptionProvider)
                    {
                        await MarkQueuedAsync(candidate, SessionQueueCodes.SubscriptionLimit).ConfigureAwait(false);
                        continue;
                    }

                    // D17: a session that may write needs its workspace's writer lease; while another writer
                    // (session or verification run) holds it, this one waits without blocking the others.
                    if (candidate.Mode == "write"
                        && await leases.TryAcquireAsync(candidate.Workspace_Path, "session", candidate.Id, candidate.Ticket_Id).ConfigureAwait(false) is not null)
                    {
                        await MarkQueuedAsync(candidate, SessionQueueCodes.WorkspaceBusy).ConfigureAwait(false);
                        continue;
                    }

                    next = candidate;
                    subscription = isSubscription;
                    break;
                }

                if (next is null)
                {
                    return;
                }

                var gate = Gate(next.Id);
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var row = await ReadRowAsync(next.Id, default).ConfigureAwait(false);
                    if (row is null || row.Status != "queued")
                    {
                        await leases.ReleaseAsync(next.Id).ConfigureAwait(false);
                        continue;
                    }

                    var mode = ModeOf(row.Mode);
                    var approvalMode = mode == AgentMode.Write ? ApprovalPreferences.ModeOf(row.Approval_Mode) : ApprovalMode.ReadOnly;
                    var live = new Live(row.Id, row.Project_Id, row.Ticket_Id, KindOf(row.Provider_Kind), options.RingCapacity)
                    {
                        Seq = row.Last_Seq,
                        BaseSeq = row.Last_Seq,
                        Subscription = subscription,
                        Workspace = row.Workspace_Path,
                        Mode = mode,
                        ApprovalMode = approvalMode,
                    };
                    _live[row.Id] = live;
                    await SetLiveStatusAsync(live, SessionStatus.Starting, null, null, default).ConfigureAwait(false);
                    _ = Task.Run(() => LaunchAsync(live, row));
                }
                finally
                {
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

    private async Task LaunchAsync(Live live, SessionRow row)
    {
        var ct = live.Life.Token;
        IAgentSession? agent = null;
        try
        {
            var profile = await providers.ResolveAsync(live.Kind, row.Profile_Id, ct).ConfigureAwait(false);
            var access = mcp.Grant(live.Id, live.ProjectId, live.TicketId);
            var mode = ModeOf(row.Mode);
            var effectiveApproval = mode == AgentMode.Write ? live.ApprovalMode : ApprovalMode.ReadOnly;
            var spec = new AgentSessionSpec(live.Id, row.Workspace_Path, mode, profile, row.Model ?? profile.Model, row.System_Prompt,
                row.Output_Schema, access.Endpoint, access.BearerToken, row.Cli_Session_Id, effectiveApproval);
            agent = await launcher.StartAsync(spec, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AgentStartException or ProviderException or OperationCanceledException or IOException
                                       or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            var (code, message) = ex switch
            {
                AgentStartException a => (a.Code, a.Message),
                ProviderException p => (p.Code, p.Message),
                OperationCanceledException => (live.StopCode ?? "cancelled", "The session was stopped before it started."),
                _ => ("start_failed", "The agent could not start: " + redactor.Redact(ex.Message)),
            };
            var status = ex is OperationCanceledException ? live.StopStatus ?? SessionStatus.Cancelled : SessionStatus.Failed;
            await FinishAsync(live, status, code, message).ConfigureAwait(false);
            return;
        }

        var gate = Gate(live.Id);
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

            await SetLiveStatusAsync(live, SessionStatus.Idle, null, null, CancellationToken.None).ConfigureAwait(false);
            await ApplyPendingApprovalModeAsync(live, CancellationToken.None).ConfigureAwait(false);
            await DispatchNextAsync(live, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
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

                var gate = Gate(live.Id);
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
            SessionStatus status;
            string? code;
            string? detail;
            if (live.StopStatus is { } stop)
            {
                (status, code, detail) = (stop, live.StopCode, live.StopDetail);
            }
            else if (live.TurnActive || live.Status == SessionStatus.AwaitingApproval)
            {
                (status, code, detail) = (SessionStatus.Failed, "process_exited", $"The agent process exited unexpectedly (exit code {exitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}).");
            }
            else
            {
                (status, code, detail) = (SessionStatus.Completed, null, null);
            }

            await FinishAsync(live, status, code, detail).ConfigureAwait(false);
            await agent.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task FlushLoopAsync(Live live)
    {
        using var timer = new PeriodicTimer(options.FlushInterval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(live.Life.Token).ConfigureAwait(false))
            {
                var gate = Gate(live.Id);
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
        var gate = Gate(live.Id);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (live.Finished)
            {
                return;
            }

            live.Finished = true;
            live.IdleTimer?.Dispose();
            await FlushPartialAsync(live, complete: false, default).ConfigureAwait(false);
            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
                "UPDATE approval_requests SET status = 'expired', resolved_at = @now WHERE session_id = @id AND status = 'pending'", new
                {
                    id = live.Id,
                    now = Now(),
                }, tx))).ConfigureAwait(false);
            await SetLiveStatusAsync(live, status, code, detail is null ? null : redactor.Redact(detail), default, ended: true).ConfigureAwait(false);
            mcp.Revoke(live.Id);
            _live.TryRemove(live.Id, out _);
            await live.Life.CancelAsync().ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            log.LogError(ex, "Session {Session}: could not record the end of the session.", live.Id);
            _live.TryRemove(live.Id, out _);
        }
        finally
        {
            live.Done.TrySetResult();
            gate.Release();
        }

        try
        {
            await leases.ReleaseAsync(live.Id).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            log.LogError(ex, "Session {Session}: could not release its workspace lease.", live.Id);
        }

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

    // ================================================================ events (caller holds the session gate)

    private async Task HandleEventAsync(Live live, AgentEvent e)
    {
        switch (e.Kind)
        {
            case AgentEventKind.Started:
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
                break;
            case AgentEventKind.MessageDelta:
                await OnDeltaAsync(live, redactor.Redact(e.Text)).ConfigureAwait(false);
                break;
            case AgentEventKind.MessageCompleted:
                await OnMessageCompletedAsync(live, redactor.Redact(e.Text)).ConfigureAwait(false);
                break;
            case AgentEventKind.ToolStarted:
                var redactedInput = RedactJson(e.Input);
                if (live.Agent?.Capabilities.ApprovalRequests == false)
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
                        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
                            """
                            INSERT OR IGNORE INTO approval_requests(id, session_id, ticket_id, request_id, tool_name, payload_json, status, decided_by,
                                                                    policy_reason, created_at, resolved_at)
                            VALUES (@id, @session, @ticket, @requestId, @tool, @payload, 'denied', 'policy', @reason, @now, @now)
                            """, new
                            {
                                id = Ulid.NewUlid(time.GetUtcNow()),
                                session = live.Id,
                                ticket = live.TicketId,
                                requestId,
                                tool = e.ToolName,
                                payload = redactedInput?.ToJsonString() ?? "{}",
                                reason = policyReason,
                                now = Now(),
                            }, tx))).ConfigureAwait(false);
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
                break;
            case AgentEventKind.ToolCompleted:
                await EmitAsync(live, "toolCompleted", new
                {
                    callId = e.CallId,
                    output = Truncate(redactor.Redact(e.Text), ToolOutputLimit),
                    isError = e.IsError == true,
                }, persist: true, default).ConfigureAwait(false);
                break;
            case AgentEventKind.ApprovalRequested:
                await OnApprovalRequestedAsync(live, e).ConfigureAwait(false);
                break;
            case AgentEventKind.Usage:
                await EmitAsync(live, "usage", new
                {
                    usage = RedactJson(e.Usage),
                }, persist: true, default).ConfigureAwait(false);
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

    private async Task OnDeltaAsync(Live live, string text)
    {
        if (live.PartialId is null)
        {
            live.PartialId = Ulid.NewUlid(time.GetUtcNow());
            live.PartialSeqFirst = live.Seq + 1;
            live.PartialCreatedAt = Now();
            live.Partial.Clear();
            live.FlushedLength = -1;
        }

        live.Partial.Append(text);
        await EmitAsync(live, "delta", new
        {
            messageId = live.PartialId,
            text,
        }, persist: false, default).ConfigureAwait(false);
        if (live.Partial.Length - Math.Max(live.FlushedLength, 0) >= FlushBytes)
        {
            await FlushPartialAsync(live, complete: false, default).ConfigureAwait(false);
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

        // The completed text is authoritative (deltas may have been redacted chunk by chunk).
        live.Partial.Clear();
        live.Partial.Append(text);
        var id = live.PartialId;
        await EmitAsync(live, "message", new
        {
            messageId = id,
            text,
        }, persist: false, default).ConfigureAwait(false);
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

        var content = live.Partial.ToString();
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

        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            INSERT OR IGNORE INTO approval_requests(id, session_id, ticket_id, request_id, tool_name, payload_json, status, policy_reason, created_at)
            VALUES (@id, @session, @ticket, @requestId, @tool, @payload, 'pending', @reason, @now)
            """, new
            {
                id = Ulid.NewUlid(time.GetUtcNow()),
                session = live.Id,
                ticket = live.TicketId,
                requestId,
                tool = e.ToolName,
                payload = input?.ToJsonString() ?? "{}",
                reason = policy.Reason,
                now = Now(),
            }, tx))).ConfigureAwait(false);
        await EmitAsync(live, "approvalRequested", new
        {
            requestId,
            toolName = e.ToolName,
            callId = e.CallId,
            input,
            description = e.Description is null ? null : redactor.Redact(e.Description),
            reason = redactor.Redact(policy.Reason),
            canRemember = live.TicketId is not null && PermissionPolicy.RulePatterns(e.ToolName, input, context).Count > 0,
        }, persist: true, default).ConfigureAwait(false);
        await SetLiveStatusAsync(live, SessionStatus.AwaitingApproval, null, null, default).ConfigureAwait(false);
    }

    /// <summary>D15 tiers 1 and 3: answered at once, recorded for audit; a denial is also shown in the chat.</summary>
    private async Task DecideByPolicyAsync(Live live, string requestId, AgentEvent e, JsonNode? input, PolicyDecision policy)
    {
        var allow = policy.Verdict == PolicyVerdict.Allow;
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            INSERT OR IGNORE INTO approval_requests(id, session_id, ticket_id, request_id, tool_name, payload_json, status, decided_by,
                                                    policy_reason, created_at, resolved_at)
            VALUES (@id, @session, @ticket, @requestId, @tool, @payload, @status, 'policy', @reason, @now, @now)
            """, new
            {
                id = Ulid.NewUlid(time.GetUtcNow()),
                session = live.Id,
                ticket = live.TicketId,
                requestId,
                tool = e.ToolName,
                payload = input?.ToJsonString() ?? "{}",
                status = allow ? "allowed" : "denied",
                reason = policy.Reason,
                now = Now(),
            }, tx))).ConfigureAwait(false);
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
        var effectiveMode = live.Mode == AgentMode.Write ? live.ApprovalMode : ApprovalMode.ReadOnly;
        return new PolicyContext(live.Workspace, approved, rules, effectiveMode);
    }

    private async Task OnTurnCompletedAsync(Live live, AgentEvent e)
    {
        await FlushPartialAsync(live, complete: true, default).ConfigureAwait(false);
        live.TurnActive = false;
        var usage = RedactJson(e.Usage);
        await EmitAsync(live, "turnCompleted", new
        {
            status = e.Status,
            code = e.Code,
            message = e.IsError == true ? redactor.Redact(e.Text) : null,
            structured = RedactJson(e.Structured),
            usage,
        }, persist: true, default).ConfigureAwait(false);
        // Persisted (outbox) so the workflow engine gets the step result even if it is busy or the app restarts.
        await db.WriteAsync(async (c, tx) =>
        {
            if (usage is not null)
            {
                await c.ExecuteAsync(new CommandDefinition("UPDATE agent_sessions SET usage_json = @usage WHERE id = @id", new
                {
                    id = live.Id,
                    usage = usage.ToJsonString(),
                }, tx)).ConfigureAwait(false);
            }

            await EventStore.AppendAsync(c, tx, EventEnvelope.Create(SessionEventTypes.TurnCompleted, new
            {
                sessionId = live.Id,
                status = e.Status,
                isError = e.IsError == true,
                code = e.Code,
                message = e.IsError == true ? redactor.Redact(e.Text) : null,
                structured = RedactJson(e.Structured),
            }, live.ProjectId, live.TicketId, live.Id, at: time.GetUtcNow())).ConfigureAwait(false);
        }).ConfigureAwait(false);
        outbox.Notify();

        if (e.Code == "auth_expired")
        {
            // D5: stop and ask the user to sign in again with the official command; never retry silently.
            await providers.MarkAuthExpiredAsync(live.Kind, e.Text ?? "Sign-in expired.").ConfigureAwait(false);
            live.StopStatus = SessionStatus.Failed;
            live.StopCode = "auth_expired";
            live.StopDetail = StopDetailFor(live.Kind, "auth_expired");
            _ = Task.Run(() => DisposeAgentAsync(live));
            return;
        }

        if (e.Code is "rate_limited" or "provider_policy")
        {
            // D5: a usage limit or a refusal by the provider stops the session and waits for the user. Never retried,
            // never switched to API billing behind the user's back; queued messages stay queued.
            live.StopStatus = SessionStatus.Failed;
            live.StopCode = e.Code;
            live.StopDetail = StopDetailFor(live.Kind, e.Code);
            _ = Task.Run(() => DisposeAgentAsync(live));
            return;
        }

        await ApplyPendingApprovalModeAsync(live, default).ConfigureAwait(false);
        await DispatchNextAsync(live, default).ConfigureAwait(false);
    }

    internal static string StopDetailFor(ProviderKind kind, string code)
    {
        if (kind is ProviderKind.GeminiCli or ProviderKind.OpenCode)
        {
            return code switch
            {
                "auth_expired" => kind == ProviderKind.GeminiCli
                    ? "Gemini CLI sign-in expired. Re-authenticate using the official gemini CLI in your terminal inside KanbanShift's isolated provider home (GEMINI_CLI_HOME), then send a message to continue."
                    : "OpenCode sign-in expired. Re-authenticate using the official opencode CLI in your terminal inside KanbanShift's isolated provider home (XDG_CONFIG_HOME / XDG_DATA_HOME), then send a message to continue.",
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
        live.TurnActive = true;
        await SetLiveStatusAsync(live, SessionStatus.Running, null, null, ct).ConfigureAwait(false);
        try
        {
            await agent.SendAsync(next.Content, ct).ConfigureAwait(false);
        }
        catch (AgentStartException ex)
        {
            live.TurnActive = false;
            await EmitAsync(live, "error", new
            {
                code = ex.Code,
                message = ex.Message,
            }, persist: true, ct).ConfigureAwait(false);
        }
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
            try
            {
                await agent.SteerAsync(text, ct).ConfigureAwait(false);
            }
            catch (AgentStartException ex)
            {
                throw new SessionException(ex.Code, ex.Message);
            }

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
    private async Task MarkQueuedAsync(SessionRow row, string code)
    {
        if (row.Status_Code == code)
        {
            return;
        }

        await db.WriteAsync(async (c, tx) =>
        {
            var n = await c.ExecuteAsync(new CommandDefinition(
                "UPDATE agent_sessions SET status_code = @code WHERE id = @id AND status = 'queued' AND status_code IS NOT @code", new
                {
                    id = row.Id,
                    code,
                }, tx)).ConfigureAwait(false);
            if (n > 0)
            {
                await AppendChangedAsync(c, tx, row.Id, row.Project_Id, row.Ticket_Id, "queued", code, default).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
        outbox.Notify();
    }

    private async Task MarkAllQueuedAsync(string code)
    {
        List<SessionRow> queued;
        await using (var c = await db.OpenReadAsync().ConfigureAwait(false))
        {
            queued = [.. await c.QueryAsync<SessionRow>(new CommandDefinition(
                $"SELECT {SessionColumns} FROM agent_sessions WHERE status = 'queued' AND status_code IS NOT @code LIMIT 50", new
                {
                    code,
                })).ConfigureAwait(false)];
        }

        foreach (var row in queued)
        {
            await MarkQueuedAsync(row, code).ConfigureAwait(false);
        }
    }

    /// <summary>A finished session continues: its CLI session is resumed (plan §8) with the new message queued.</summary>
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
    }

    // ================================================================ persistence helpers

    private async Task EmitAsync<T>(Live live, string type, T data, bool persist, CancellationToken ct)
    {
        var seq = ++live.Seq;
        var at = Now();
        var element = JsonSerializer.SerializeToElement(data, EventEnvelope.Json);
        var dto = new SessionEventDto(seq, type, at, element);
        lock (live.Ring)
        {
            live.Ring.Enqueue(dto);
            while (live.Ring.Count > live.RingCapacity)
            {
                live.Ring.Dequeue();
            }
        }

        if (persist)
        {
            await db.WriteAsync(async (c, tx) =>
            {
                await c.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO session_events(session_id, seq, type, payload_json, at) VALUES (@id, @seq, @type, @payload, @at)", new
                    {
                        id = live.Id,
                        seq,
                        type,
                        payload = element.GetRawText(),
                        at,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                await c.ExecuteAsync(new CommandDefinition("UPDATE agent_sessions SET last_seq = MAX(last_seq, @seq) WHERE id = @id", new
                {
                    id = live.Id,
                    seq,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }

        // Streamed only to the ticket's group: board clients never receive deltas.
        realtime.Enqueue(new EventEnvelope(Ulid.NewUlid(time.GetUtcNow()), SessionEventTypes.Event, at,
            JsonSerializer.SerializeToElement(dto, EventEnvelope.Json), null, live.TicketId, live.Id, null, seq));
    }

    private async Task SetLiveStatusAsync(Live live, SessionStatus status, string? code, string? detail, CancellationToken ct, bool ended = false)
    {
        var changed = live.Status != status || code is not null || ended;
        live.Status = status;
        if (!changed)
        {
            return;
        }

        var value = StatusDb(status);
        await db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE agent_sessions SET status = @value, status_code = @code, status_detail = @detail,
                    ended_at = CASE WHEN @ended THEN @now ELSE ended_at END
                WHERE id = @id
                """, new
                {
                    id = live.Id,
                    value,
                    code,
                    detail,
                    ended,
                    now = Now(),
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            await AppendChangedAsync(c, tx, live.Id, live.ProjectId, live.TicketId, value, code, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        outbox.Notify();
        await EmitAsync(live, "status", new
        {
            status = value,
            code,
            detail,
        }, persist: true, ct).ConfigureAwait(false);
    }

    private async Task SetRowStatusAsync(SessionRow row, string status, string? code, string? detail, bool ended, CancellationToken ct)
    {
        await db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE agent_sessions SET status = @status, status_code = @code, status_detail = @detail,
                    ended_at = CASE WHEN @ended THEN @now ELSE ended_at END
                WHERE id = @id
                """, new
                {
                    id = row.Id,
                    status,
                    code,
                    detail,
                    ended,
                    now = Now(),
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            await AppendChangedAsync(c, tx, row.Id, row.Project_Id, row.Ticket_Id, status, code, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        outbox.Notify();
    }

    private Task AppendChangedAsync(SqliteConnection c, SqliteTransaction tx, string id, string projectId, string? ticketId, string status, string? code,
        CancellationToken ct) =>
        EventStore.AppendAsync(c, tx, EventEnvelope.Create(SessionEventTypes.Changed, new
        {
            sessionId = id,
            status,
            code,
        }, projectId, ticketId, id, at: time.GetUtcNow()), ct);

    private static Task<int> InsertMessageAsync(SqliteConnection c, SqliteTransaction tx, string id, string sessionId, long seq, string role, string content,
        string status, long now, CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO session_messages(id, session_id, seq_first, seq_last, role, content, status, created_at, completed_at)
            VALUES (@id, @sessionId, @seq, @seq, @role, @content, @status, @now, CASE WHEN @status = 'complete' THEN @now END)
            """, new
            {
                id,
                sessionId,
                seq,
                role,
                content,
                status,
                now,
            }, tx, cancellationToken: ct));

    private async Task<SessionRow?> ReadRowAsync(string id, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QuerySingleOrDefaultAsync<SessionRow>(new CommandDefinition($"SELECT {SessionColumns} FROM agent_sessions WHERE id = @id", new
        {
            id,
        }, cancellationToken: ct)).ConfigureAwait(false);
    }

    private async Task<SessionDto> ToDtoAsync(SessionRow row, CancellationToken ct)
    {
        int? position = null;
        if (row.Status == "queued")
        {
            await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
            position = 1 + await c.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM agent_sessions WHERE status = 'queued' AND (queued_at < @at OR (queued_at = @at AND id < @id))", new
                {
                    at = row.Queued_At,
                    id = row.Id,
                }, cancellationToken: ct)).ConfigureAwait(false);
        }

        var kind = KindOf(row.Provider_Kind);
        var mode = ModeOf(row.Mode);
        var isLive = _live.TryGetValue(row.Id, out var live);
        var lastSeq = isLive ? live!.Seq : row.Last_Seq;
        var approvalMode = mode != AgentMode.Write
            ? ApprovalMode.ReadOnly
            : isLive
                ? live!.ApprovalMode
                : ApprovalPreferences.ModeOf(row.Approval_Mode);
        var pendingApprovalMode = mode == AgentMode.Write && isLive ? live!.PendingApprovalMode : null;
        return new SessionDto(row.Id, row.Project_Id, row.Ticket_Id, kind, row.Profile_Id, row.Model, mode, StatusOf(row.Status),
            row.Status_Code, row.Status_Detail, lastSeq, launcher.CapabilitiesOf(kind).LiveSteering,
            row.Usage_Json is null ? null : JsonElement.Parse(row.Usage_Json), row.Created_At, row.Started_At, row.Ended_At, position,
            approvalMode, pendingApprovalMode);
    }

    private static bool IsSubscription(IReadOnlyList<ProviderStatusDto> statuses, ProviderKind kind, string? profileId)
    {
        var profiles = statuses.FirstOrDefault(s => s.Kind == kind)?.Profiles ?? [];
        var profile = profileId is null ? profiles.FirstOrDefault(p => p.IsDefault) : profiles.FirstOrDefault(p => p.Id == profileId);
        return profile?.AuthMode != ProfileAuthMode.ApiKey;
    }

    private SemaphoreSlim Gate(string sessionId) => _gates.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));

    private long Now() => time.GetUtcNow().ToUnixTimeMilliseconds();

    private JsonNode? RedactJson(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        var text = node.ToJsonString();
        var redacted = redactor.Redact(text);
        if (redacted == text)
        {
            return node.DeepClone();
        }

        try
        {
            return JsonNode.Parse(redacted);
        }
        catch (JsonException)
        {
            return JsonValue.Create(redacted);
        }
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + $"\n… ({text.Length - max} more characters)";

    private static string ValidateText(string? text)
    {
        var value = (text ?? "").Trim();
        if (value.Length == 0)
        {
            throw new SessionException("invalid_message", "Write a message first.");
        }

        if (value.Length > MaxMessageLength)
        {
            throw new SessionException("invalid_message", "The message is too long.");
        }

        return value;
    }

    private static string DefaultBrief(TicketDetailDto ticket) =>
        $"""
        You are helping with Jira ticket {ticket.IssueKey}: {ticket.Title}.
        The working directory is the project's repository. Call the kanbanshift MCP tool `kanbanshift_get_ticket_context` with issueKey
        "{ticket.IssueKey}" for the description, acceptance criteria, comments and linked issues before answering.
        """;

    private static bool IsTerminal(string status) => status is "completed" or "failed" or "cancelled" or "interrupted";

    private static string KindDb(ProviderKind kind) => JsonNamingPolicy.CamelCase.ConvertName(kind.ToString());

    private static ProviderKind KindOf(string value) => Enum.Parse<ProviderKind>(value, ignoreCase: true);

    private static string ModeDb(AgentMode mode) => mode switch
    {
        AgentMode.Write => "write",
        AgentMode.Review => "review",
        _ => "ask",
    };

    private static AgentMode ModeOf(string value) => value switch
    {
        "write" => AgentMode.Write,
        "review" => AgentMode.Review,
        _ => AgentMode.Ask,
    };

    private static string StatusDb(SessionStatus status) => JsonNamingPolicy.CamelCase.ConvertName(status.ToString());

    private static SessionStatus StatusOf(string value) => Enum.Parse<SessionStatus>(value, ignoreCase: true);
}
