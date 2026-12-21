using System.Collections.Concurrent;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Realtime;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Sessions.SessionLogs;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Sessions.AgentSummaries;

/// <summary>
/// Aggregates live and recent board-card agent summaries across interactive terminals (JSONL log tailing)
/// and structured <see cref="SessionManager"/> sessions, emitting rate-limited <c>AgentSummaryChanged</c>
/// events over SignalR (at most once every 2s per agent, never raw terminal bytes).
/// </summary>
internal sealed class AgentSummaryService : IAgentSummaries, IHostedService, IDisposable
{
    private readonly SqliteDatabase _db;
    private readonly RealtimeBatcher _realtime;
    private readonly SecretRedactor _redactor;
    private readonly ISessionLogReader _logReader;
    private readonly StructuredSessionTracker _structured;
    private readonly IEnumerable<ITerminalSessionSource> _terminalSources;
    private readonly IWorkflow? _workflow;
    private readonly AgentSummaryOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<AgentSummaryService> _log;
    private readonly AgentSummaryThrottler _throttler;

    private readonly ConcurrentDictionary<string, TerminalTrack> _terminals = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WorkflowCardDto> _workflowCache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _pollLoop;

    private sealed class TerminalTrack
    {
        public Lock Gate { get; } = new();
        public required TerminalSessionDescriptor Descriptor { get; set; }
        public ISessionLogTailer? Tailer { get; set; }
        public SessionLogSnapshot? Snapshot { get; set; }
        public bool FinalPollDone { get; set; }
    }

    private sealed record PersistedSessionRow(
        string Id,
        string Project_Id,
        string Ticket_Id,
        string Provider_Kind,
        string? Model,
        string? Effort,
        string Mode,
        string Status,
        string? Status_Code,
        string? Status_Detail,
        string? Usage_Json,
        string? Workflow_Step,
        long Created_At,
        long? Started_At,
        long? Ended_At);

    private sealed record LeaseTicketRow(string Ticket_Id, string Holder_Kind);

    public AgentSummaryService(
        SqliteDatabase db,
        RealtimeBatcher realtime,
        SecretRedactor redactor,
        ISessionLogReader logReader,
        StructuredSessionTracker structured,
        IEnumerable<ITerminalSessionSource> terminalSources,
        AgentSummaryOptions options,
        TimeProvider time,
        ILogger<AgentSummaryService> log,
        IWorkflow? workflow = null)
    {
        _db = db;
        _realtime = realtime;
        _redactor = redactor;
        _logReader = logReader;
        _structured = structured;
        _terminalSources = terminalSources;
        _workflow = workflow;
        _options = options;
        _time = time;
        _log = log;
        _throttler = new AgentSummaryThrottler(options.EmitMinInterval, time, EmitRealtime);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _structured.Updated += OnStructuredUpdated;
        foreach (var source in _terminalSources)
        {
            source.Changed += OnTerminalChanged;
        }

        _cts = new CancellationTokenSource();
        _pollLoop = Task.Run(() => PollLoopAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _structured.Updated -= OnStructuredUpdated;
        foreach (var source in _terminalSources)
        {
            source.Changed -= OnTerminalChanged;
        }

        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        if (_pollLoop is not null)
        {
            try
            {
                await _pollLoop.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                // Shutdown timeout.
            }
        }
    }

    public void Dispose()
    {
        _throttler.Dispose();
        _cts?.Dispose();
        _pollGate.Dispose();
    }

    public async Task<IReadOnlyList<AgentSummaryDto>> ListForProjectAsync(string projectId, CancellationToken ct = default)
    {
        await PollTerminalsOnceAsync(ct).ConfigureAwait(false);

        var workflows = await LoadWorkflowMapAsync(projectId, ct).ConfigureAwait(false);
        var terminalLeases = await LoadTerminalLeaseTicketsAsync(ct).ConfigureAwait(false);
        var persisted = await LoadLatestPersistedSessionsAsync(projectId, ct).ConfigureAwait(false);
        var liveStructured = _structured.SnapshotForProject(projectId).ToDictionary(s => s.TicketId, StringComparer.Ordinal);
        var liveTerminals = CollectProjectTerminals(projectId);

        var ticketIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in persisted.Keys)
        {
            ticketIds.Add(id);
        }

        foreach (var id in liveStructured.Keys)
        {
            ticketIds.Add(id);
        }

        foreach (var id in liveTerminals.Keys)
        {
            ticketIds.Add(id);
        }

        var results = new List<AgentSummaryDto>(ticketIds.Count);
        foreach (var ticketId in ticketIds.OrderBy(id => id, StringComparer.Ordinal))
        {
            workflows.TryGetValue(ticketId, out var wf);
            liveTerminals.TryGetValue(ticketId, out var terminalPair);
            liveStructured.TryGetValue(ticketId, out var structuredSnap);
            persisted.TryGetValue(ticketId, out var persistedRow);

            var hasTerminalLease = terminalLeases.Contains(ticketId)
                || (terminalPair.Descriptor is { HoldsWorkspaceLease: true, IsReadOnly: false } && IsActiveTerminalStatus(terminalPair.Descriptor.Status));

            var summary = BuildBestSummaryForTicket(
                projectId,
                ticketId,
                wf,
                terminalPair.Descriptor,
                terminalPair.Snapshot,
                structuredSnap,
                persistedRow,
                hasTerminalLease);
            if (summary is not null)
            {
                results.Add(summary);
            }
        }

        return results;
    }

    internal async Task PollTerminalsOnceAsync(CancellationToken ct = default)
    {
        var allDescriptors = new List<TerminalSessionDescriptor>();
        foreach (var source in _terminalSources)
        {
            allDescriptors.AddRange(source.ListAll(includeEnded: true));
        }

        if (allDescriptors.Count == 0 && _terminals.IsEmpty)
        {
            return;
        }

        await _pollGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var descriptor in allDescriptors)
            {
                await UpdateAndPollTerminalAsync(descriptor, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _pollGate.Release();
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        var interval = _options.TerminalPollInterval > TimeSpan.Zero ? _options.TerminalPollInterval : TimeSpan.FromMilliseconds(500);
        using var timer = new PeriodicTimer(interval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await PollTerminalsOnceAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogDebug(ex, "Terminal session-log poll iteration failed.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Service stopping.
        }
    }

    private void OnTerminalChanged(TerminalSessionDescriptor descriptor)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _pollGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    await UpdateAndPollTerminalAsync(descriptor, CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    _pollGate.Release();
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Failed handling terminal change for {TerminalId}.", descriptor.TerminalId);
            }
        }, CancellationToken.None);
    }

    private void OnStructuredUpdated(StructuredSessionTracker.StructuredSummarySnapshot snapshot)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var wf = await RefreshWorkflowCardAsync(snapshot.ProjectId, snapshot.TicketId, CancellationToken.None).ConfigureAwait(false);
                var terminalLeases = await LoadTerminalLeaseTicketsAsync(CancellationToken.None).ConfigureAwait(false);
                var activeTerminal = FindActiveTerminalForTicket(snapshot.TicketId);
                var hasTerminalLease = terminalLeases.Contains(snapshot.TicketId)
                    || (activeTerminal is { HoldsWorkspaceLease: true, IsReadOnly: false });

                if (activeTerminal is not null)
                {
                    // An interactive terminal is active on this ticket; let terminal summary lead while propagating pause state.
                    var track = _terminals.TryGetValue(activeTerminal.TerminalId, out var t) ? t : null;
                    SessionLogSnapshot? logSnap = null;
                    if (track is not null)
                    {
                        lock (track.Gate)
                        {
                            logSnap = track.Snapshot;
                        }
                    }

                    var termSummary = BuildFromTerminal(activeTerminal, logSnap, wf, snapshot, hasTerminalLease);
                    _throttler.Publish(termSummary);
                    return;
                }

                var summary = BuildFromStructured(snapshot, wf, hasTerminalLease);
                _throttler.Publish(summary);
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Failed publishing structured agent summary for ticket {TicketId}.", snapshot.TicketId);
            }
        }, CancellationToken.None);
    }

    private async Task UpdateAndPollTerminalAsync(TerminalSessionDescriptor descriptor, CancellationToken ct)
    {
        var track = _terminals.GetOrAdd(descriptor.TerminalId, _ => new TerminalTrack
        {
            Descriptor = descriptor,
        });

        bool descriptorChanged;
        bool shouldPoll;
        ISessionLogTailer? tailer;
        lock (track.Gate)
        {
            descriptorChanged = track.Descriptor != descriptor;
            track.Descriptor = descriptor;
            if (IsActiveTerminalStatus(descriptor.Status))
            {
                track.FinalPollDone = false;
                shouldPoll = true;
            }
            else
            {
                shouldPoll = !track.FinalPollDone;
            }

            tailer = track.Tailer;
        }

        if (shouldPoll && tailer is null)
        {
            var logPath = LocateTerminalLogPath(descriptor);
            if (logPath is not null)
            {
                var created = _logReader.CreateTailer(descriptor.Provider, logPath, descriptor.PermissionMode, descriptor.Model);
                lock (track.Gate)
                {
                    track.Tailer ??= created;
                    tailer = track.Tailer;
                }
            }
        }

        SessionLogSnapshot? newSnapshot = null;
        if (shouldPoll && tailer is not null)
        {
            newSnapshot = await tailer.PollAsync(ct).ConfigureAwait(false);
        }

        SessionLogSnapshot? currentSnapshot;
        var changed = descriptorChanged || newSnapshot is not null;
        lock (track.Gate)
        {
            if (newSnapshot is not null)
            {
                track.Snapshot = newSnapshot;
            }

            if (!IsActiveTerminalStatus(descriptor.Status))
            {
                track.FinalPollDone = true;
            }

            currentSnapshot = track.Snapshot;
        }

        if (!changed)
        {
            return;
        }

        // If another active terminal (such as the ticket's writable code terminal) leads this ticket, do not let
        // a secondary or ended terminal overwrite the card's live summary.
        var preferredActive = FindActiveTerminalForTicket(descriptor.TicketId);
        if (preferredActive is not null
            && !string.Equals(preferredActive.TerminalId, descriptor.TerminalId, StringComparison.Ordinal)
            && IsPreferredTerminal(preferredActive, descriptor))
        {
            return;
        }

        var wf = await RefreshWorkflowCardAsync(descriptor.ProjectId, descriptor.TicketId, ct).ConfigureAwait(false);
        var structuredSnap = _structured.SnapshotForTicket(descriptor.TicketId);
        var hasTerminalLease = descriptor.HoldsWorkspaceLease && !descriptor.IsReadOnly && IsActiveTerminalStatus(descriptor.Status);
        var summary = BuildFromTerminal(descriptor, currentSnapshot, wf, structuredSnap, hasTerminalLease);
        _throttler.Publish(summary);
    }

    private string? LocateTerminalLogPath(TerminalSessionDescriptor descriptor)
    {
        if (descriptor.Provider == ProviderKind.ClaudeCode)
        {
            return SessionLogLocator.FindClaudeSessionLog(descriptor.WorkspacePath, descriptor.CliSessionId, _options.ClaudeProjectsRoot);
        }

        if (descriptor.Provider == ProviderKind.Codex)
        {
            return SessionLogLocator.FindCodexRolloutLog(
                descriptor.CodexHomePath,
                descriptor.CliSessionId,
                descriptor.WorkspacePath,
                descriptor.StartedAt ?? descriptor.CreatedAt);
        }

        return null;
    }

    private AgentSummaryDto? BuildBestSummaryForTicket(
        string projectId,
        string ticketId,
        WorkflowCardDto? wf,
        TerminalSessionDescriptor? terminal,
        SessionLogSnapshot? terminalSnap,
        StructuredSessionTracker.StructuredSummarySnapshot? liveStructured,
        PersistedSessionSummary? persisted,
        bool hasTerminalLease)
    {
        if (terminal is not null && IsActiveTerminalStatus(terminal.Status))
        {
            return BuildFromTerminal(terminal, terminalSnap, wf, liveStructured, hasTerminalLease);
        }

        if (liveStructured is not null && IsActiveSessionStatus(liveStructured.Status))
        {
            return BuildFromStructured(liveStructured, wf, hasTerminalLease);
        }

        var terminalDto = terminal is null ? null : BuildFromTerminal(terminal, terminalSnap, wf, liveStructured, hasTerminalLease);
        var structuredDto = liveStructured is not null
            ? BuildFromStructured(liveStructured, wf, hasTerminalLease)
            : persisted is not null
                ? BuildFromPersisted(projectId, persisted, wf, hasTerminalLease)
                : null;

        if (terminalDto is null)
        {
            return structuredDto;
        }

        if (structuredDto is null)
        {
            return terminalDto;
        }

        return terminalDto.UpdatedAt >= structuredDto.UpdatedAt ? terminalDto : structuredDto;
    }

    private AgentSummaryDto BuildFromTerminal(
        TerminalSessionDescriptor d,
        SessionLogSnapshot? snap,
        WorkflowCardDto? wf,
        StructuredSessionTracker.StructuredSummarySnapshot? structuredSnap,
        bool hasTerminalLease)
    {
        var isPausedWorkflow = IsWorkflowPausedForTerminal(hasTerminalLease, wf, structuredSnap);

        var needsUser = IsActiveTerminalStatus(d.Status) && (snap?.NeedsUser == true);
        var needsReason = needsUser ? (snap?.NeedsUserReason ?? "Needs your answer") : null;
        var status = MapTerminalStatus(d.Status, snap, needsUser, isPausedWorkflow);

        var lastLine = snap?.LastLine;
        if (string.IsNullOrWhiteSpace(lastLine))
        {
            if (d.Status == "failed" && !string.IsNullOrWhiteSpace(d.ErrorDetail))
            {
                lastLine = AgentLineFormatter.Format(d.ErrorDetail, _redactor);
            }
            else if (d.Status == "queued" && !string.IsNullOrWhiteSpace(d.WaitingDetail))
            {
                lastLine = AgentLineFormatter.Format(d.WaitingDetail, _redactor);
            }
        }

        var updatedAt = Math.Max(snap?.UpdatedAt ?? 0, d.EndedAt ?? d.StartedAt ?? d.CreatedAt);
        var model = snap?.Model ?? d.Model;
        var effort = snap?.Effort ?? d.Effort;
        var role = string.IsNullOrWhiteSpace(d.Role) ? "code" : d.Role;

        return WithWorkflowMetadata(new AgentSummaryDto(
            d.TicketId,
            d.ProjectId,
            status,
            d.Provider,
            model,
            effort,
            lastLine,
            snap?.ContextPercent,
            needsUser,
            needsReason,
            updatedAt)
        {
            ActiveRole = role,
            IsTerminalPaused = isPausedWorkflow,
            Source = "terminal",
            TerminalId = d.TerminalId,
            TokenUsage = ToAgentTokenUsage(snap?.LatestUsage),
        }, wf);
    }

    private AgentSummaryDto BuildFromStructured(
        StructuredSessionTracker.StructuredSummarySnapshot s,
        WorkflowCardDto? wf,
        bool hasTerminalLease)
    {
        var waitingWorkspace = s.Status == SessionStatus.Queued && string.Equals(s.StatusCode, SessionQueueCodes.WorkspaceBusy, StringComparison.OrdinalIgnoreCase);
        var isPausedTerminal = hasTerminalLease && (waitingWorkspace || string.Equals(wf?.Waiting, WorkflowWaiting.WorkspaceBusy, StringComparison.OrdinalIgnoreCase));
        var status = isPausedTerminal
            ? AgentSummaryStatuses.PausedTerminal
            : MapSessionStatus(s.Status);
        var needsUser = s.NeedsUser || s.Status == SessionStatus.AwaitingApproval;
        var needsReason = needsUser ? (s.NeedsUserReason ?? "Approval needed") : null;

        return WithWorkflowMetadata(new AgentSummaryDto(
            s.TicketId,
            s.ProjectId,
            status,
            s.Provider,
            s.Model,
            s.Effort,
            s.LastLine,
            s.ContextPercent,
            needsUser,
            needsReason,
            s.UpdatedAt)
        {
            ActiveRole = s.ActiveRole,
            IsTerminalPaused = isPausedTerminal,
            Source = "session",
            SessionId = s.SessionId,
        }, wf);
    }

    private AgentSummaryDto BuildFromPersisted(
        string projectId,
        PersistedSessionSummary p,
        WorkflowCardDto? wf,
        bool hasTerminalLease)
    {
        var waitingWorkspace = p.Status == SessionStatus.Queued && string.Equals(p.StatusCode, SessionQueueCodes.WorkspaceBusy, StringComparison.OrdinalIgnoreCase);
        var isPausedTerminal = hasTerminalLease && (waitingWorkspace || string.Equals(wf?.Waiting, WorkflowWaiting.WorkspaceBusy, StringComparison.OrdinalIgnoreCase));
        var status = isPausedTerminal
            ? AgentSummaryStatuses.PausedTerminal
            : MapSessionStatus(p.Status);
        var needsUser = p.Status == SessionStatus.AwaitingApproval;
        var needsReason = needsUser ? "Approval needed" : null;

        return WithWorkflowMetadata(new AgentSummaryDto(
            p.TicketId,
            projectId,
            status,
            p.Provider,
            p.Model,
            p.Effort,
            p.LastLine,
            p.ContextPercent,
            needsUser,
            needsReason,
            p.UpdatedAt)
        {
            ActiveRole = p.ActiveRole,
            IsTerminalPaused = isPausedTerminal,
            Source = "session",
            SessionId = p.SessionId,
            TokenUsage = p.TokenUsage,
        }, wf);
    }

    private static AgentSummaryDto WithWorkflowMetadata(AgentSummaryDto dto, WorkflowCardDto? wf)
    {
        if (wf is null)
        {
            return dto;
        }

        return dto with
        {
            CodeProvider = wf.CodeProvider,
            CodeModel = wf.CodeModel,
            CodeEffort = wf.CodeEffort,
            ReviewProvider = wf.ReviewProvider,
            ReviewModel = wf.ReviewModel,
            ReviewEffort = wf.ReviewEffort,
        };
    }

    internal static bool IsWorkflowPausedForTerminal(
        bool hasTerminalLease,
        WorkflowCardDto? wf,
        StructuredSessionTracker.StructuredSummarySnapshot? structuredSnap)
    {
        if (!hasTerminalLease)
        {
            return false;
        }

        var waitingWorkspace = structuredSnap is { Status: SessionStatus.Queued }
            && string.Equals(structuredSnap.StatusCode, SessionQueueCodes.WorkspaceBusy, StringComparison.OrdinalIgnoreCase);
        return waitingWorkspace
            || string.Equals(wf?.Waiting, WorkflowWaiting.WorkspaceBusy, StringComparison.OrdinalIgnoreCase);
    }

    internal static string MapTerminalStatus(string terminalStatus, SessionLogSnapshot? snap, bool needsUser, bool isPausedWorkflow)
    {
        if (needsUser)
        {
            return AgentSummaryStatuses.NeedsUser;
        }

        return terminalStatus switch
        {
            "queued" => AgentSummaryStatuses.Waiting,
            "starting" or "running" when snap is null => AgentSummaryStatuses.Waiting,
            "starting" or "running" => snap?.TurnCompleted == true
                ? (isPausedWorkflow ? AgentSummaryStatuses.PausedTerminal : AgentSummaryStatuses.Waiting)
                : AgentSummaryStatuses.Running,
            "exited" => AgentSummaryStatuses.Completed,
            "stopped" => AgentSummaryStatuses.Cancelled,
            "failed" => AgentSummaryStatuses.Failed,
            "interrupted" => AgentSummaryStatuses.Interrupted,
            _ => AgentSummaryStatuses.Waiting,
        };
    }

    private static string MapSessionStatus(SessionStatus status) => status switch
    {
        SessionStatus.Queued => AgentSummaryStatuses.Waiting,
        SessionStatus.Starting or SessionStatus.Running => AgentSummaryStatuses.Running,
        SessionStatus.AwaitingApproval => AgentSummaryStatuses.NeedsUser,
        SessionStatus.Idle => AgentSummaryStatuses.Waiting,
        SessionStatus.Completed => AgentSummaryStatuses.Completed,
        SessionStatus.Failed => AgentSummaryStatuses.Failed,
        SessionStatus.Cancelled => AgentSummaryStatuses.Cancelled,
        SessionStatus.Interrupted => AgentSummaryStatuses.Interrupted,
        _ => AgentSummaryStatuses.Waiting,
    };

    private static bool IsActiveTerminalStatus(string status) =>
        status is "queued" or "starting" or "running";

    private static bool IsActiveSessionStatus(SessionStatus status) =>
        status is SessionStatus.Queued or SessionStatus.Starting or SessionStatus.Running or SessionStatus.AwaitingApproval or SessionStatus.Idle;

    private Dictionary<string, (TerminalSessionDescriptor Descriptor, SessionLogSnapshot? Snapshot)> CollectProjectTerminals(string projectId)
    {
        var result = new Dictionary<string, (TerminalSessionDescriptor Descriptor, SessionLogSnapshot? Snapshot)>(StringComparer.Ordinal);
        foreach (var source in _terminalSources)
        {
            foreach (var descriptor in source.ListForProject(projectId, includeEnded: true))
            {
                SessionLogSnapshot? snap = null;
                if (_terminals.TryGetValue(descriptor.TerminalId, out var track))
                {
                    lock (track.Gate)
                    {
                        snap = track.Snapshot;
                    }
                }

                if (!result.TryGetValue(descriptor.TicketId, out var existing) || IsPreferredTerminal(descriptor, existing.Descriptor))
                {
                    result[descriptor.TicketId] = (descriptor, snap);
                }
            }
        }

        return result;
    }

    private TerminalSessionDescriptor? FindActiveTerminalForTicket(string ticketId)
    {
        TerminalSessionDescriptor? best = null;
        foreach (var source in _terminalSources)
        {
            foreach (var d in source.ListAll(includeEnded: false))
            {
                if (!string.Equals(d.TicketId, ticketId, StringComparison.Ordinal) || !IsActiveTerminalStatus(d.Status))
                {
                    continue;
                }

                if (best is null || IsPreferredTerminal(d, best))
                {
                    best = d;
                }
            }
        }

        return best;
    }

    private static bool IsPreferredTerminal(TerminalSessionDescriptor candidate, TerminalSessionDescriptor existing)
    {
        var candActive = IsActiveTerminalStatus(candidate.Status);
        var existActive = IsActiveTerminalStatus(existing.Status);
        if (candActive != existActive)
        {
            return candActive;
        }

        if (candActive && candidate.IsReadOnly != existing.IsReadOnly)
        {
            return !candidate.IsReadOnly;
        }

        var candTs = candidate.EndedAt ?? candidate.StartedAt ?? candidate.CreatedAt;
        var existTs = existing.EndedAt ?? existing.StartedAt ?? existing.CreatedAt;
        return candTs >= existTs;
    }

    private async Task<Dictionary<string, WorkflowCardDto>> LoadWorkflowMapAsync(string projectId, CancellationToken ct)
    {
        var map = new Dictionary<string, WorkflowCardDto>(StringComparer.Ordinal);
        if (_workflow is null)
        {
            return map;
        }

        var cards = await _workflow.ListCardsAsync(projectId, ct).ConfigureAwait(false);
        foreach (var card in cards)
        {
            map[card.TicketId] = card;
            _workflowCache[card.TicketId] = card;
        }

        return map;
    }

    private async Task<WorkflowCardDto?> RefreshWorkflowCardAsync(string projectId, string ticketId, CancellationToken ct)
    {
        if (_workflow is null)
        {
            return null;
        }

        try
        {
            var cards = await _workflow.ListCardsAsync(projectId, ct).ConfigureAwait(false);
            WorkflowCardDto? found = null;
            foreach (var card in cards)
            {
                _workflowCache[card.TicketId] = card;
                if (string.Equals(card.TicketId, ticketId, StringComparison.Ordinal))
                {
                    found = card;
                }
            }

            return found;
        }
        catch (Exception)
        {
            return _workflowCache.TryGetValue(ticketId, out var cached) ? cached : null;
        }
    }

    private async Task<HashSet<string>> LoadTerminalLeaseTicketsAsync(CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        await using var c = await _db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<LeaseTicketRow>(new CommandDefinition(
            "SELECT ticket_id, holder_kind FROM workspace_leases WHERE ticket_id IS NOT NULL AND (holder_kind = 'terminal' OR holder_id LIKE 'terminal:%')",
            cancellationToken: ct)).ConfigureAwait(false);
        foreach (var row in rows)
        {
            set.Add(row.Ticket_Id);
        }

        return set;
    }

    private sealed record PersistedSessionSummary(
        string SessionId,
        string TicketId,
        ProviderKind Provider,
        string? Model,
        string? Effort,
        string ActiveRole,
        SessionStatus Status,
        string? StatusCode,
        string? LastLine,
        int? ContextPercent,
        AgentTokenUsageDto? TokenUsage,
        long UpdatedAt);

    private async Task<Dictionary<string, PersistedSessionSummary>> LoadLatestPersistedSessionsAsync(string projectId, CancellationToken ct)
    {
        var result = new Dictionary<string, PersistedSessionSummary>(StringComparer.Ordinal);
        await using var c = await _db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = (await c.QueryAsync<PersistedSessionRow>(new CommandDefinition(
            """
            SELECT id, project_id, ticket_id, provider_kind, model, effort, mode, status, status_code, status_detail, usage_json,
                workflow_step, created_at, started_at, ended_at
            FROM agent_sessions
            WHERE project_id = @projectId AND ticket_id IS NOT NULL
            ORDER BY
                CASE WHEN status IN ('queued', 'starting', 'running', 'awaitingApproval', 'idle') THEN 0 ELSE 1 END,
                COALESCE(ended_at, started_at, created_at) DESC,
                created_at DESC,
                id DESC
            """, new
            {
                projectId,
            }, cancellationToken: ct)).ConfigureAwait(false)).ToList();

        var latestByTicket = new List<PersistedSessionRow>();
        var seenTickets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (seenTickets.Add(row.Ticket_Id))
            {
                latestByTicket.Add(row);
            }
        }

        if (latestByTicket.Count == 0)
        {
            return result;
        }

        var sessionIds = latestByTicket.Select(r => r.Id).ToArray();
        var latestMessages = (await c.QueryAsync<(string SessionId, string Content, long At)>(new CommandDefinition(
            """
            SELECT m.session_id, m.content, COALESCE(m.completed_at, m.created_at) AS at
            FROM session_messages m
            WHERE m.session_id IN @ids AND m.role = 'assistant'
            ORDER BY m.seq_last DESC, m.created_at DESC
            """, new
            {
                ids = sessionIds,
            }, cancellationToken: ct)).ConfigureAwait(false))
            .GroupBy(m => m.SessionId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        foreach (var row in latestByTicket)
        {
            if (!Enum.TryParse<ProviderKind>(row.Provider_Kind, ignoreCase: true, out var provider))
            {
                continue;
            }

            if (!Enum.TryParse<SessionStatus>(row.Status, ignoreCase: true, out var status))
            {
                status = SessionStatus.Completed;
            }

            var mode = row.Mode switch
            {
                "write" => AgentMode.Write,
                "review" => AgentMode.Review,
                _ => AgentMode.Ask,
            };

            string? lastLine = null;
            long updatedAt = row.Ended_At ?? row.Started_At ?? row.Created_At;
            if (latestMessages.TryGetValue(row.Id, out var msg))
            {
                lastLine = AgentLineFormatter.ExtractLastMeaningfulLine(msg.Content, _redactor);
                if (msg.At > updatedAt)
                {
                    updatedAt = msg.At;
                }
            }

            if (lastLine is null && !string.IsNullOrWhiteSpace(row.Status_Detail))
            {
                lastLine = AgentLineFormatter.Format(row.Status_Detail, _redactor);
            }

            var pct = StructuredUsageCalculator.ComputeContextPercent(provider, row.Model, row.Usage_Json);
            var tokenUsage = ParseStructuredUsageJson(provider, row.Usage_Json);
            var role = StructuredSessionTracker.RoleFor(mode, row.Workflow_Step);
            result[row.Ticket_Id] = new PersistedSessionSummary(
                row.Id,
                row.Ticket_Id,
                provider,
                row.Model,
                row.Effort,
                role,
                status,
                row.Status_Code,
                lastLine,
                pct,
                tokenUsage,
                updatedAt);
        }

        return result;
    }

    private void EmitRealtime(AgentSummaryDto summary)
    {
        var envelope = new EventEnvelope(
            Ulid.NewUlid(_time.GetUtcNow()),
            AgentSummaryEventTypes.Changed,
            summary.UpdatedAt,
            JsonSerializer.SerializeToElement(summary, EventEnvelope.Json),
            summary.ProjectId,
            null,
            summary.SessionId,
            null,
            null);
        _realtime.Enqueue(envelope);
    }

    internal static AgentTokenUsageDto? ToAgentTokenUsage(SessionLogTokenUsage? usage)
    {
        if (usage is null)
        {
            return null;
        }

        var input = PositiveOrNull(usage.InputTokens);
        var output = PositiveOrNull(usage.OutputTokens);
        var cacheRead = PositiveOrNull(usage.CacheReadInputTokens);
        var cacheCreation = PositiveOrNull(usage.CacheCreationInputTokens);
        var total = PositiveOrNull(usage.TotalTokens);
        if (input is null && output is null && cacheRead is null && cacheCreation is null && total is null)
        {
            return null;
        }

        var contextWindow = usage.ContextWindow is > 0 ? usage.ContextWindow : null;
        var reportedCost = usage.ReportedCostUsd is >= 0 ? usage.ReportedCostUsd : null;
        return new AgentTokenUsageDto(input, output, cacheRead, cacheCreation, total, contextWindow, reportedCost);
    }

    internal static AgentTokenUsageDto? ParseStructuredUsageJson(ProviderKind provider, string? usageJson)
    {
        if (string.IsNullOrWhiteSpace(usageJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(usageJson);
            return ParseStructuredUsageElement(provider, doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AgentTokenUsageDto? ParseStructuredUsageElement(ProviderKind provider, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        long? input = null;
        long? output = null;
        long? cacheRead = null;
        long? cacheCreation = null;
        long? total = null;
        long? contextWindow = null;
        decimal? reportedCost = null;

        if (provider == ProviderKind.ClaudeCode)
        {
            var usage = root.TryGetProperty("usage", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;
            input = PositiveOrNull(ReadUsageLong(usage, "input_tokens", "inputTokens"));
            cacheCreation = PositiveOrNull(ReadUsageLong(usage, "cache_creation_input_tokens", "cacheCreationInputTokens"));
            cacheRead = PositiveOrNull(ReadUsageLong(usage, "cache_read_input_tokens", "cacheReadInputTokens"));
            output = PositiveOrNull(ReadUsageLong(usage, "output_tokens", "outputTokens"));

            var explicitTotal = PositiveOrNull(ReadUsageLong(usage, "total_tokens", "totalTokens"));
            var sum = (input ?? 0) + (cacheCreation ?? 0) + (cacheRead ?? 0) + (output ?? 0);
            total = explicitTotal ?? PositiveOrNull(sum);
            contextWindow = PositiveOrNull(ReadUsageLong(root, "contextWindow", "context_window"))
                ?? PositiveOrNull(ReadUsageLong(usage, "contextWindow", "context_window"));
            reportedCost = ReadUsageDecimal(root, "costUsd", "total_cost_usd", "costUSD", "totalCostUSD");
        }
        else if (provider == ProviderKind.Codex)
        {
            var bucket = root;
            if (root.TryGetProperty("last", out var lastObj) && lastObj.ValueKind == JsonValueKind.Object)
            {
                bucket = lastObj;
            }
            else if (root.TryGetProperty("last_token_usage", out var snakeLast) && snakeLast.ValueKind == JsonValueKind.Object)
            {
                bucket = snakeLast;
            }
            else if (root.TryGetProperty("total", out var totalObj) && totalObj.ValueKind == JsonValueKind.Object)
            {
                bucket = totalObj;
            }
            else if (root.TryGetProperty("total_token_usage", out var snakeTotal) && snakeTotal.ValueKind == JsonValueKind.Object)
            {
                bucket = snakeTotal;
            }

            input = PositiveOrNull(ReadUsageLong(bucket, "inputTokens", "input_tokens"));
            output = PositiveOrNull(ReadUsageLong(bucket, "outputTokens", "output_tokens"));
            cacheRead = PositiveOrNull(ReadUsageLong(bucket, "cachedInputTokens", "cached_input_tokens"));
            cacheCreation = PositiveOrNull(ReadUsageLong(bucket, "cacheWriteInputTokens", "cache_write_input_tokens"));

            var explicitTotal = PositiveOrNull(ReadUsageLong(bucket, "totalTokens", "total_tokens"));
            var sum = (input ?? 0) + (output ?? 0);
            total = explicitTotal ?? PositiveOrNull(sum);
            contextWindow = PositiveOrNull(ReadUsageLong(root, "modelContextWindow", "model_context_window", "contextWindow", "context_window"));
        }
        else
        {
            var usage = root.TryGetProperty("usage", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;
            input = PositiveOrNull(ReadUsageLong(usage, "inputTokens", "input_tokens", "promptTokenCount", "promptTokens", "prompt_tokens", "input"));
            output = PositiveOrNull(ReadUsageLong(usage, "outputTokens", "output_tokens", "candidatesTokenCount", "completionTokens", "completion_tokens", "output"));
            cacheRead = PositiveOrNull(ReadUsageLong(usage, "cachedReadTokens", "cached_tokens", "cached"));

            var explicitTotal = PositiveOrNull(ReadUsageLong(usage, "totalTokens", "total_tokens", "totalTokenCount"));
            var sum = (input ?? 0) + (output ?? 0);
            total = explicitTotal ?? PositiveOrNull(sum);
            contextWindow = PositiveOrNull(ReadUsageLong(root, "contextWindow", "modelContextWindow"))
                ?? PositiveOrNull(ReadUsageLong(usage, "contextWindow", "modelContextWindow"));
        }

        if (input is null && output is null && cacheRead is null && cacheCreation is null && total is null)
        {
            return null;
        }

        return new AgentTokenUsageDto(input, output, cacheRead, cacheCreation, total, contextWindow, reportedCost);
    }

    private static long? PositiveOrNull(long? value) => value is > 0 ? value : null;

    private static long? ReadUsageLong(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static decimal? ReadUsageDecimal(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var value) && value >= 0)
            {
                return value;
            }
        }

        return null;
    }
}
