using System.Collections.Concurrent;
using System.Threading.Channels;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Realtime;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Infrastructure.Terminals;
using KanbanShift.Infrastructure.Windows;
using KanbanShift.Modules.McpProxy.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Terminals.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Terminals;

public sealed class TerminalOptions
{
    /// <summary>D33: in-memory scrollback ring buffer size per terminal (~2 MB default).</summary>
    public int ScrollbackCapacityBytes { get; set; } = 2 * 1024 * 1024;

    /// <summary>Coalesce SignalR terminalOutput chunks over this window (~60 fps).</summary>
    public TimeSpan OutputFlushInterval { get; set; } = TimeSpan.FromMilliseconds(16);

    /// <summary>Maximum number of ended terminal descriptors kept in memory for inspection and usage aggregation.</summary>
    public int MaxEndedHistory { get; set; } = 100;

    /// <summary>Optional override for <c>%USERPROFILE%\.claude\projects</c> (used in automated tests).</summary>
    public string? ClaudeProjectsRoot { get; set; }

    /// <summary>Backoff delays for Codex rollout session ID discovery (B06).</summary>
    public IReadOnlyList<TimeSpan> CodexDiscoveryDelays { get; set; } =
    [
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
    ];
}

/// <summary>
/// Manages durable interactive ConPTY terminal sessions: SQLite metadata persistence (D33), startup recovery,
/// Codex rollout ID capture (B06), server-side resume assessment, atomic terminal replacement, 1 writable + 3 read-only
/// terminals per ticket (B24), ~2 MB in-memory scrollback, scoped SignalR streaming, MCP grants, and D17/D33 leases.
/// </summary>
internal sealed partial class TerminalManager(
    TerminalHost host,
    TerminalDaemon daemon,
    TerminalStore store,
    TerminalResumeAssessor resumeAssessor,
    IProviderRegistry providers,
    IAgentMcpProxy mcp,
    ITickets tickets,
    IProjectsFacade projects,
    ISessions sessions,
    ISessionLogReader logReader,
    IWorkflow workflow,
    IWorkspaceLeases leases,
    IAgentSlotCoordinator slots,
    IEnumerable<ITicketWorkspaceLookup> workspaceLookups,
    IHubContext<AppHub> hub,
    RealtimeBatcher realtime,
    SecretRedactor redactor,
    AppPaths paths,
    TerminalOptions options,
    TimeProvider time,
    ILogger<TerminalManager> log) : ITerminalsModule, ITerminalPrograms, ITerminalHubHandler, ITicketRemovalHook, IEventHandler, IHostedService, IDisposable
{
    private const int ImmediateFlushChars = 32 * 1024;
    internal static readonly TimeSpan RecentInputWindow = TimeSpan.FromMilliseconds(250);
    private const int MaxReadOnlyTerminalsPerTicket = TerminalResumeAssessor.MaxReadOnlyTerminalsPerTicket;
    internal const int MaxShellTerminalsPerTicket = 4;

    private readonly ConcurrentDictionary<string, LiveTerminal> _terminals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _activeByTicket = new(StringComparer.Ordinal);
    private readonly KeyedResources<SemaphoreSlim> _ticketLocks = new(() => new SemaphoreSlim(1, 1));
    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _queueLock = new(1, 1);
    private Action? _onCapacityChanged;
    private Action? _onLeaseReleased;
    private volatile bool _stopping;
    private int _disposed;
    private long _lastOutputUtcMs;

    public event Action<TerminalDescriptor>? Changed;

    private sealed class LiveTerminal
    {
        public LiveTerminal(
            string id,
            string projectId,
            string? ticketId,
            string? ticketKey,
            TerminalKind kind,
            ResolvedProfile? profile,
            ProviderKind provider,
            string? profileId,
            string? model,
            string? effort,
            TerminalRole role,
            bool isReadOnly,
            TerminalPermissionMode permissionMode,
            string? cliSessionId,
            string? resumedFromSessionId,
            string? replacedTerminalId,
            string workspacePath,
            string? codexHomePath,
            short cols,
            short rows,
            long createdAt,
            int scrollbackCapacityBytes)
        {
            Id = id;
            ProjectId = projectId;
            TicketId = ticketId;
            TicketKey = ticketKey;
            Kind = kind;
            Profile = profile;
            Provider = provider;
            ProfileId = profileId;
            Model = model;
            Effort = effort;
            Role = role;
            IsReadOnly = isReadOnly;
            PermissionMode = permissionMode;
            CliSessionId = cliSessionId;
            ResumedFromSessionId = resumedFromSessionId;
            ReplacedTerminalId = replacedTerminalId;
            WorkspacePath = workspacePath;
            CodexHomePath = codexHomePath;
            Cols = cols;
            Rows = rows;
            CreatedAt = createdAt;
            Scrollback = new ScrollbackRingBuffer(scrollbackCapacityBytes);
            Output = new TerminalOutputBuffer(id);
        }

        /// <param name="running">The program outlived the app (D41).</param>
        public static LiveTerminal FromPersisted(TerminalSessionRecord row, string? ticketKey, int scrollbackCapacityBytes, bool running = false)
        {
            var isReadOnly = row.Kind == TerminalKind.Agent
                             && (row.Role == TerminalRole.Review || row.PermissionMode == TerminalPermissionMode.ReadOnly);
            var live = new LiveTerminal(
                row.Id,
                row.ProjectId,
                row.TicketId,
                ticketKey,
                row.Kind,
                profile: null,
                row.Provider,
                row.ProfileId,
                row.Model,
                row.Effort,
                row.Role,
                isReadOnly,
                row.PermissionMode,
                row.CliSessionId,
                row.ResumedFromSessionId,
                row.ReplacedTerminalId,
                row.WorkspacePath,
                row.CodexHomePath,
                cols: 120,
                rows: 32,
                row.CreatedAt,
                scrollbackCapacityBytes)
            {
                StartedAt = row.StartedAt,
                EndedAt = row.EndedAt,
                HiddenAt = row.HiddenAt,
                Status = row.Status,
                ExitCode = row.ExitCode,
                ErrorDetail = row.ErrorDetail,
                FinishedFlag = running ? 0 : 1,
            };
            if (!running)
            {
                live.Done.TrySetResult();
            }

            return live;
        }

        public string Id { get; }
        public string ProjectId { get; }
        public string? TicketId { get; }
        public string? TicketKey { get; }
        public TerminalKind Kind { get; }
        public ResolvedProfile? Profile { get; }
        public ProviderKind Provider { get; }
        public string? ProfileId { get; }
        public bool IsSubscription => Profile?.AuthMode != ProfileAuthMode.ApiKey;
        public string? Model { get; }
        public string? Effort { get; }
        public TerminalRole Role { get; }
        public bool IsReadOnly { get; }
        public TerminalPermissionMode PermissionMode { get; }
        public string? CliSessionId { get; set; }
        public string? ResumedFromSessionId { get; }
        public string? ReplacedTerminalId { get; }
        public string WorkspacePath { get; }
        public string? CodexHomePath { get; }
        public short Cols { get; set; }
        public short Rows { get; set; }
        public long CreatedAt { get; }
        public long? StartedAt { get; set; }
        public long? EndedAt { get; set; }
        public long? HiddenAt { get; set; }
        public TerminalStatus Status { get; set; } = TerminalStatus.Queued;
        public string? WaitingCode { get; set; }
        public string? WaitingDetail { get; set; }
        public bool HoldsWorkspaceLease { get; set; }
        public bool HoldsSlot { get; set; }
        public int? ExitCode { get; set; }
        public string? ErrorDetail { get; set; }
        public string? StopReason { get; set; }
        public string? McpConfigPath { get; set; }
        public bool HasMcpGrant { get; set; }
        public string? McpToken { get; set; }
        public ITerminalProcess? Process { get; set; }
        public ScrollbackRingBuffer Scrollback { get; }
        public TerminalOutputBuffer Output { get; }
        private long _lastInputUtcTicks;
        public Channel<bool> OutputSignal { get; } = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
        });
        public Task? OutputFlushTask { get; set; }
        public CancellationTokenSource? DiscoveryCts { get; set; }
        public Task? DiscoveryTask { get; set; }
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int FinishedFlag;

        public void RecordInput(DateTimeOffset utcNow) =>
            Interlocked.Exchange(ref _lastInputUtcTicks, utcNow.UtcTicks);

        public DateTimeOffset? LastInputUtc
        {
            get
            {
                var ticks = Interlocked.Read(ref _lastInputUtcTicks);
                return ticks > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
            }
        }

        public bool IsActive => Status is TerminalStatus.Queued or TerminalStatus.Starting or TerminalStatus.Running;

        public TerminalSessionRecord ToRecord() => new(
            Id,
            ProjectId,
            TicketId,
            Provider,
            ProfileId,
            Model,
            Effort,
            Role,
            PermissionMode,
            CliSessionId,
            ResumedFromSessionId,
            ReplacedTerminalId,
            WorkspacePath,
            CodexHomePath,
            Status,
            ExitCode,
            ErrorDetail,
            CreatedAt,
            StartedAt,
            EndedAt,
            HiddenAt,
            Kind,
            Kind == TerminalKind.Chat ? Id : null);

        public TerminalDescriptor ToDescriptor(ResumeInfo? resume) => new(
            Id,
            ProjectId,
            TicketId,
            TicketKey,
            Provider,
            ProfileId,
            Model,
            Effort,
            Role,
            IsReadOnly,
            PermissionMode,
            CliSessionId,
            ResumedFromSessionId,
            WorkspacePath,
            CodexHomePath,
            Status,
            WaitingCode,
            WaitingDetail,
            HoldsWorkspaceLease,
            ExitCode,
            ErrorDetail,
            Cols,
            Rows,
            CreatedAt,
            StartedAt,
            EndedAt)
        {
            Kind = Kind,
            ChatSessionId = Kind == TerminalKind.Chat ? Id : null,
            ReplacedTerminalId = ReplacedTerminalId,
            HiddenAt = HiddenAt,
            Resume = resume,
        };
    }

    // ================================================================ IEventHandler

    public bool CanHandle(string eventType) => eventType == ProviderEvents.Changed;

    public Task HandleAsync(EventEnvelope envelope, CancellationToken ct) =>
        resumeAssessor.RefreshProvidersAsync(ct);

    // ================================================================ hosted service

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _onCapacityChanged = () => _ = Task.Run(PumpQueueAsync);
        _onLeaseReleased = () => _ = Task.Run(PumpQueueAsync);
        slots.CapacityChanged += _onCapacityChanged;
        leases.Released += _onLeaseReleased;

        await AdoptSurvivorsAsync(cancellationToken).ConfigureAwait(false);
        var recovered = await store.MarkActiveInterruptedAsync(Now(), [.. _terminals.Keys], cancellationToken).ConfigureAwait(false);
        if (recovered > 0)
        {
            log.LogInformation("Marked {Count} interactive terminal session(s) interrupted after restart.", recovered);
        }

        var visibleRows = await store.ListVisibleAsync(Math.Max(50, options.MaxEndedHistory), cancellationToken).ConfigureAwait(false);
        if (visibleRows.Count == 0)
        {
            return;
        }

        var ticketKeys = new Dictionary<string, string?>(StringComparer.Ordinal);
        var validProjects = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var row in visibleRows)
        {
            if (row.TicketId is null)
            {
                if (row.Kind != TerminalKind.Chat)
                {
                    continue;
                }

                if (!validProjects.TryGetValue(row.ProjectId, out var projectExists))
                {
                    projectExists = await projects.GetAsync(row.ProjectId, cancellationToken).ConfigureAwait(false) is not null;
                    validProjects[row.ProjectId] = projectExists;
                }

                if (!projectExists)
                {
                    continue;
                }

                var chatHydrated = LiveTerminal.FromPersisted(row, ticketKey: null, options.ScrollbackCapacityBytes);
                _terminals.TryAdd(chatHydrated.Id, chatHydrated);
                continue;
            }

            if (!ticketKeys.TryGetValue(row.TicketId, out var issueKey))
            {
                var ticket = await tickets.GetAsync(row.TicketId, cancellationToken).ConfigureAwait(false);
                issueKey = ticket?.IssueKey;
                ticketKeys[row.TicketId] = issueKey;
            }

            if (issueKey is null)
            {
                continue;
            }

            var hydrated = LiveTerminal.FromPersisted(row, issueKey, options.ScrollbackCapacityBytes);
            _terminals.TryAdd(hydrated.Id, hydrated);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping = true;
        UnsubscribeEvents();

        var active = _terminals.Values.Where(t => t.IsActive).ToList();
        var tasks = active.Select(t => t.Process is { OutlivesApp: true } process
            ? process.LeaveAsync()
            : StopInternalAsync(t, "app_stopped", cancellationToken));
        try
        {
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            log.LogWarning("Some interactive terminals did not stop before shutdown.");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        UnsubscribeEvents();
        foreach (var live in _terminals.Values)
        {
            live.DiscoveryCts?.Cancel();
            live.DiscoveryCts?.Dispose();
        }

        _ticketLocks.Dispose();

        _queueLock.Dispose();
    }

    private void UnsubscribeEvents()
    {
        if (_onCapacityChanged is not null)
        {
            slots.CapacityChanged -= _onCapacityChanged;
            _onCapacityChanged = null;
        }

        if (_onLeaseReleased is not null)
        {
            leases.Released -= _onLeaseReleased;
            _onLeaseReleased = null;
        }
    }

    // ================================================================ ITicketRemovalHook

    public async Task OnTicketRemovedAsync(string ticketId, CancellationToken ct = default)
    {
        List<LiveTerminal> activeForTicket;
        lock (_stateLock)
        {
            activeForTicket = [];
            if (_activeByTicket.TryGetValue(ticketId, out var ids))
            {
                foreach (var id in ids)
                {
                    if (_terminals.TryGetValue(id, out var live) && live.IsActive)
                    {
                        activeForTicket.Add(live);
                    }
                }
            }
        }

        foreach (var live in activeForTicket)
        {
            await StopInternalAsync(live, "ticket_removed", ct).ConfigureAwait(false);
        }

        await store.HideAllForTicketAsync(ticketId, Now(), ct).ConfigureAwait(false);
        lock (_stateLock)
        {
            _activeByTicket.Remove(ticketId);
            foreach (var stale in _terminals.Values.Where(t => string.Equals(t.TicketId, ticketId, StringComparison.Ordinal)).ToList())
            {
                _terminals.TryRemove(stale.Id, out _);
            }
        }
    }

    // ================================================================ ITerminalsModule facade

    public Task RefreshProviderCacheAsync(CancellationToken ct = default) =>
        resumeAssessor.RefreshProvidersAsync(ct);

    public async Task<TerminalDescriptor> StartAsync(string ticketId, StartTerminalRequest request, CancellationToken ct = default)
    {
        if (_stopping)
        {
            throw new TerminalException("shutting_down", "KanbanShift is shutting down.");
        }

        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false)
                     ?? throw new TerminalException("not_found", "Ticket not found.");

        using var ticketLockReference = _ticketLocks.Rent(ticket.Id);
        var ticketLock = ticketLockReference.Value;
        await RequestTiming.WaitForLockAsync(ticketLock, ct).ConfigureAwait(false);
        try
        {
            return await StartUnderTicketLockAsync(ticket, request, ct).ConfigureAwait(false);
        }
        finally
        {
            ticketLock.Release();
        }
    }

    private async Task<TerminalDescriptor> StartUnderTicketLockAsync(TicketDetailDto ticket, StartTerminalRequest request, CancellationToken ct)
    {
        if ((request.Kind ?? TerminalKind.Agent) == TerminalKind.Shell)
        {
            return await StartShellUnderTicketLockAsync(ticket, request, ct).ConfigureAwait(false);
        }

        SessionResumeInfo? resumeInfo = null;
        if (!string.IsNullOrWhiteSpace(request.ResumeSessionId))
        {
            resumeInfo = await sessions.GetResumeInfoAsync(request.ResumeSessionId.Trim(), ct).ConfigureAwait(false)
                         ?? throw new TerminalException("session_not_found", "Session to resume was not found.");
            if (!string.Equals(resumeInfo.TicketId, ticket.Id, StringComparison.Ordinal))
            {
                throw new TerminalException("invalid_request", "That session does not belong to this ticket.");
            }

            if (string.IsNullOrWhiteSpace(resumeInfo.CliSessionId))
            {
                throw new TerminalException("not_resumable", "This session does not have a resumable CLI session ID yet.");
            }

            if (request.Provider is { } requestedProvider && requestedProvider != resumeInfo.Provider)
            {
                throw new TerminalException("invalid_request", "Cannot resume a session with a different provider CLI.");
            }
        }

        var isReviewResume = resumeInfo is not null
                             && (resumeInfo.Mode == AgentMode.Review || resumeInfo.WorkflowStep == "codeReview");

        if (resumeInfo is not null)
        {
            if (resumeInfo.Status == SessionStatus.Idle)
            {
                try
                {
                    await sessions.EndAsync(resumeInfo.SessionId, SessionStatus.Completed, "opened_in_terminal", ct).ConfigureAwait(false);
                }
                catch (SessionException ex)
                {
                    log.LogDebug("Ending idle session {Session} before terminal resume: {Code}", resumeInfo.SessionId, ex.Code);
                }
            }
            else if (resumeInfo.Status is SessionStatus.Queued or SessionStatus.Starting or SessionStatus.Running or SessionStatus.AwaitingApproval)
            {
                var busyMessage = isReviewResume
                    ? "Wait for the active review step to finish before opening it in a terminal."
                    : "Stop the active agent session before opening it in a terminal.";
                throw new TerminalException("session_active", busyMessage);
            }
        }

        var replaceId = string.IsNullOrWhiteSpace(request.ReplaceTerminalId) ? null : request.ReplaceTerminalId.Trim();
        LiveTerminal? replaceLive = null;
        if (replaceId is not null)
        {
            if (_terminals.TryGetValue(replaceId, out var existingLive))
            {
                if (!string.Equals(existingLive.TicketId, ticket.Id, StringComparison.Ordinal))
                {
                    throw new TerminalException("invalid_request", "Terminal to replace does not belong to this ticket.");
                }

                if (existingLive.Kind != TerminalKind.Agent)
                {
                    throw new TerminalException("invalid_request", "Cannot replace a workspace shell with an agent terminal.");
                }

                replaceLive = existingLive;
            }
            else
            {
                var persistedReplace = await store.GetAsync(replaceId, ct).ConfigureAwait(false)
                                       ?? throw new TerminalException("not_found", "Terminal to replace was not found.");
                if (!string.Equals(persistedReplace.TicketId, ticket.Id, StringComparison.Ordinal))
                {
                    throw new TerminalException("invalid_request", "Terminal to replace does not belong to this ticket.");
                }

                if (persistedReplace.Kind != TerminalKind.Agent)
                {
                    throw new TerminalException("invalid_request", "Cannot replace a workspace shell with an agent terminal.");
                }
            }
        }

        var workflowInfo = await workflow.GetAsync(ticket.Id, ct).ConfigureAwait(false);
        var isReview = isReviewResume || request.Role == TerminalRole.Review;
        var projectDefaults = workflowInfo?.CodeProvider is null && request.Provider is null && resumeInfo is null
            ? await workflow.GetProjectDefaultsAsync(ticket.ProjectId, ct).ConfigureAwait(false)
            : null;
        var provider = await ResolveDefaultProviderAsync(request.Provider, resumeInfo, workflowInfo, projectDefaults, isReview, ct).ConfigureAwait(false);
        var profileId = request.ProfileId ?? resumeInfo?.ProfileId ?? ResolveDefaultProfileId(provider, projectDefaults, isReview);
        var model = ResolveDefaultModel(request.Model, resumeInfo, workflowInfo, provider, isReview);
        var effort = ResolveDefaultEffort(request.Effort, resumeInfo, workflowInfo, provider, isReview);
        var cliSessionId = resumeInfo?.CliSessionId ?? (string.IsNullOrWhiteSpace(request.CliSessionId) ? null : request.CliSessionId.Trim());

        TerminalRole role;
        bool isReadOnly;
        TerminalPermissionMode permissionMode;
        if (isReview)
        {
            role = TerminalRole.Review;
            isReadOnly = true;
            permissionMode = TerminalPermissionMode.ReadOnly;
        }
        else if (request.PermissionMode == TerminalPermissionMode.ReadOnly)
        {
            role = request.Role ?? TerminalRole.Code;
            isReadOnly = true;
            permissionMode = TerminalPermissionMode.ReadOnly;
        }
        else
        {
            role = TerminalRole.Code;
            isReadOnly = false;
            permissionMode = request.PermissionMode ?? TerminalPermissionMode.Default;
        }

        TerminalCommandBuilder.ValidateOptions(provider, model, effort, permissionMode, isReadOnly, cliSessionId);

        var workspacePath = await ResolveWorkspacePathAsync(ticket, resumeInfo, workflowInfo, ct).ConfigureAwait(false);
        if (!Directory.Exists(workspacePath))
        {
            throw new TerminalException("workspace_missing", "The workspace folder does not exist: " + workspacePath);
        }

        ResolvedProfile profile;
        try
        {
            profile = await providers.ResolveAsync(provider, profileId, ct).ConfigureAwait(false);
        }
        catch (ProviderException ex)
        {
            throw new TerminalException(ex.Code, ex.Message);
        }

        var providerSnapshot = await resumeAssessor.RefreshProvidersAsync(ct).ConfigureAwait(false);
        var codexHomePath = provider == ProviderKind.Codex ? profile.CodexHome : null;

        // Pre-launch resume verification: block missing transcripts or signed-out providers BEFORE stopping any replaced terminal
        // and BEFORE launching Claude `--resume` (which would otherwise exit 1 immediately).
        if (cliSessionId is not null)
        {
            string? activeWritableExcludingReplace;
            int activeReadOnlyExcludingReplace;
            lock (_stateLock)
            {
                (activeWritableExcludingReplace, activeReadOnlyExcludingReplace) = GetTicketActiveSummaryLocked(ticket.Id, excludeTerminalId: replaceId);
            }

            var assessment = resumeAssessor.AssessWithSnapshot(
                new ResumeAssessmentInput(
                    provider,
                    profile.ProfileId,
                    cliSessionId,
                    workspacePath,
                    codexHomePath,
                    isReadOnly,
                    SelfTerminalId: null,
                    ActiveWritableTerminalId: activeWritableExcludingReplace,
                    ActiveReadOnlyCount: activeReadOnlyExcludingReplace),
                providerSnapshot);

            if (assessment.State == ResumeStates.TranscriptMissing)
            {
                throw new TerminalException(ResumeStates.TranscriptMissing, assessment.Reason ?? TerminalResumeAssessor.TranscriptMissingReason);
            }

            if (assessment.State == ResumeStates.WorkspaceMissing)
            {
                throw new TerminalException(ResumeStates.WorkspaceMissing, assessment.Reason ?? "The workspace folder does not exist: " + workspacePath);
            }

            if (assessment.State == ResumeStates.SignedOut)
            {
                throw new TerminalException(ResumeStates.SignedOut, assessment.Reason ?? "Sign in to the provider before resuming.");
            }

            if (assessment.State == ResumeStates.Unsupported)
            {
                throw new TerminalException("unsupported_provider", assessment.Reason ?? "This provider does not support interactive terminal resume.");
            }
        }

        if (profile.AuthMode == ProfileAuthMode.Subscription)
        {
            var quotaError = await CheckSubscriptionQuotaLimitAsync(provider, profile.ProfileId, ct).ConfigureAwait(false);
            if (quotaError is not null)
            {
                throw new TerminalException("rate_limited", quotaError);
            }
        }

        // Check per-ticket concurrency limits BEFORE stopping any replaced terminal so we never tear down a live terminal on conflict.
        lock (_stateLock)
        {
            var (activeWritable, activeReadOnlyCount) = GetTicketActiveSummaryLocked(ticket.Id, excludeTerminalId: replaceId);
            if (!isReadOnly && activeWritable is not null)
            {
                throw new TerminalException("terminal_already_open", "This ticket already has an active writable terminal.", activeWritable);
            }

            if (isReadOnly && activeReadOnlyCount >= MaxReadOnlyTerminalsPerTicket)
            {
                throw new TerminalException(
                    "terminal_limit_reached",
                    $"This ticket already has the maximum number of read-only terminals open ({MaxReadOnlyTerminalsPerTicket}).",
                    activeWritable);
            }
        }

        var cols = (short)Math.Clamp(request.Cols ?? 120, 20, 500);
        var rows = (short)Math.Clamp(request.Rows ?? 32, 5, 200);
        var effectiveModel = model ?? profile.Model;
        var id = Ulid.NewUlid(time.GetUtcNow());
        var live = new LiveTerminal(
            id,
            ticket.ProjectId,
            ticket.Id,
            ticket.IssueKey,
            TerminalKind.Agent,
            profile,
            provider,
            profile.ProfileId,
            effectiveModel,
            effort,
            role,
            isReadOnly,
            permissionMode,
            cliSessionId,
            resumeInfo?.SessionId,
            replaceId,
            workspacePath,
            codexHomePath,
            cols,
            rows,
            Now(),
            options.ScrollbackCapacityBytes);

        // Atomic replacement: transfer workspace writer lease (and agent slot when eligible) BEFORE stopping the old
        // terminal so the workflow queue NEVER sees a lease gap and cannot sneak in between stop and start.
        if (replaceLive is not null)
        {
            bool oldHeldLease;
            bool oldHeldSlot;
            bool oldActive;
            string oldWorkspace;
            lock (_stateLock)
            {
                oldActive = replaceLive.IsActive;
                oldHeldLease = replaceLive.HoldsWorkspaceLease;
                oldHeldSlot = replaceLive.HoldsSlot;
                oldWorkspace = replaceLive.WorkspacePath;
            }

            if (oldActive)
            {
                if (oldHeldLease && !live.IsReadOnly && PathsEqual(oldWorkspace, workspacePath))
                {
                    var transferred = await leases.TransferAsync(
                        workspacePath,
                        WorkspaceLeaseHolders.ForTerminal(replaceLive.Id),
                        WorkspaceLeaseHolders.ForTerminal(live.Id),
                        ticket.Id,
                        ct).ConfigureAwait(false);
                    if (transferred)
                    {
                        lock (_stateLock)
                        {
                            replaceLive.HoldsWorkspaceLease = false;
                            live.HoldsWorkspaceLease = true;
                        }
                    }
                }

                if (oldHeldSlot)
                {
                    var slotTransferred = await slots.TryTransferAsync(
                        replaceLive.Id,
                        live.Id,
                        AgentSlotSource.Terminal,
                        live.Provider,
                        live.IsSubscription,
                        ct).ConfigureAwait(false);
                    if (slotTransferred)
                    {
                        lock (_stateLock)
                        {
                            replaceLive.HoldsSlot = false;
                            live.HoldsSlot = true;
                        }
                    }
                }

                await StopInternalAsync(replaceLive, "replaced", ct).ConfigureAwait(false);
            }
        }

        try
        {
            lock (_stateLock)
            {
                var (activeWritable, activeReadOnlyCount) = GetTicketActiveSummaryLocked(ticket.Id);
                if (!live.IsReadOnly && activeWritable is not null)
                {
                    throw new TerminalException("terminal_already_open", "This ticket already has an active writable terminal.", activeWritable);
                }

                if (live.IsReadOnly && activeReadOnlyCount >= MaxReadOnlyTerminalsPerTicket)
                {
                    throw new TerminalException(
                        "terminal_limit_reached",
                        $"This ticket already has the maximum number of read-only terminals open ({MaxReadOnlyTerminalsPerTicket}).",
                        activeWritable);
                }

                _terminals[id] = live;
                TrackActiveLocked(ticket.Id, id);
            }

            await store.InsertAsync(live.ToRecord(), ct).ConfigureAwait(false);
        }
        catch
        {
            bool releaseTransferredLease;
            bool releaseTransferredSlot;
            lock (_stateLock)
            {
                _terminals.TryRemove(id, out _);
                UntrackActiveLocked(ticket.Id, id);
                releaseTransferredLease = live.HoldsWorkspaceLease;
                live.HoldsWorkspaceLease = false;
                releaseTransferredSlot = live.HoldsSlot;
                live.HoldsSlot = false;
            }

            if (releaseTransferredLease)
            {
                await leases.ReleaseAsync(WorkspaceLeaseHolders.ForTerminal(id), CancellationToken.None).ConfigureAwait(false);
            }

            if (releaseTransferredSlot)
            {
                slots.Release(id);
            }

            throw;
        }

        await PumpQueueAsync().ConfigureAwait(false);

        TerminalDescriptor descriptor;
        lock (_stateLock)
        {
            descriptor = ToDescriptorWithResumeLocked(live);
        }

        if (descriptor.Status == TerminalStatus.Failed)
        {
            throw new TerminalException("start_failed", descriptor.ErrorDetail ?? "Could not start the terminal.");
        }

        return descriptor;
    }

    private async Task<TerminalDescriptor> StartShellUnderTicketLockAsync(TicketDetailDto ticket, StartTerminalRequest request, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(request.ResumeSessionId) || !string.IsNullOrWhiteSpace(request.CliSessionId))
        {
            throw new TerminalException("invalid_request", "Workspace shell terminals cannot resume an agent CLI session.");
        }

        var replaceId = string.IsNullOrWhiteSpace(request.ReplaceTerminalId) ? null : request.ReplaceTerminalId.Trim();
        LiveTerminal? replaceLive = null;
        if (replaceId is not null)
        {
            if (_terminals.TryGetValue(replaceId, out var existingLive))
            {
                if (!string.Equals(existingLive.TicketId, ticket.Id, StringComparison.Ordinal))
                {
                    throw new TerminalException("invalid_request", "Terminal to replace does not belong to this ticket.");
                }

                if (existingLive.Kind != TerminalKind.Shell)
                {
                    throw new TerminalException("invalid_request", "Cannot replace an agent terminal with a workspace shell.");
                }

                replaceLive = existingLive;
            }
            else
            {
                var persistedReplace = await store.GetAsync(replaceId, ct).ConfigureAwait(false)
                                       ?? throw new TerminalException("not_found", "Terminal to replace was not found.");
                if (!string.Equals(persistedReplace.TicketId, ticket.Id, StringComparison.Ordinal))
                {
                    throw new TerminalException("invalid_request", "Terminal to replace does not belong to this ticket.");
                }

                if (persistedReplace.Kind != TerminalKind.Shell)
                {
                    throw new TerminalException("invalid_request", "Cannot replace an agent terminal with a workspace shell.");
                }
            }
        }

        var workflowInfo = await workflow.GetAsync(ticket.Id, ct).ConfigureAwait(false);
        var workspacePath = await ResolveWorkspacePathAsync(ticket, resumeInfo: null, workflowInfo, ct).ConfigureAwait(false);
        workspacePath = ValidateWorkspaceDirectory(workspacePath);

        var plan = TerminalCommandBuilder.BuildShell();
        var shellName = Path.GetFileNameWithoutExtension(plan.ExecutablePath).ToLowerInvariant();

        // Check per-ticket shell limit BEFORE stopping any replaced shell so we never tear down a live shell on conflict.
        lock (_stateLock)
        {
            var activeShellCount = GetTicketActiveShellCountLocked(ticket.Id, excludeTerminalId: replaceId);
            if (activeShellCount >= MaxShellTerminalsPerTicket)
            {
                throw new TerminalException(
                    "terminal_limit_reached",
                    $"This ticket already has the maximum number of workspace shells open ({MaxShellTerminalsPerTicket}).");
            }
        }

        if (replaceLive is not null)
        {
            bool oldActive;
            lock (_stateLock)
            {
                oldActive = replaceLive.IsActive;
            }

            if (oldActive)
            {
                await StopInternalAsync(replaceLive, "replaced", ct).ConfigureAwait(false);
            }
        }

        var cols = (short)Math.Clamp(request.Cols ?? 120, 20, 500);
        var rows = (short)Math.Clamp(request.Rows ?? 32, 5, 200);
        var id = Ulid.NewUlid(time.GetUtcNow());
        var live = new LiveTerminal(
            id,
            ticket.ProjectId,
            ticket.Id,
            ticket.IssueKey,
            TerminalKind.Shell,
            profile: null,
            ProviderKind.ClaudeCode,
            profileId: null,
            model: shellName,
            effort: null,
            TerminalRole.Code,
            isReadOnly: false,
            TerminalPermissionMode.Default,
            cliSessionId: null,
            resumedFromSessionId: null,
            replacedTerminalId: replaceId,
            workspacePath,
            codexHomePath: null,
            cols,
            rows,
            Now(),
            options.ScrollbackCapacityBytes)
        {
            Status = TerminalStatus.Starting,
        };

        try
        {
            lock (_stateLock)
            {
                var activeShellCount = GetTicketActiveShellCountLocked(ticket.Id);
                if (activeShellCount >= MaxShellTerminalsPerTicket)
                {
                    throw new TerminalException(
                        "terminal_limit_reached",
                        $"This ticket already has the maximum number of workspace shells open ({MaxShellTerminalsPerTicket}).");
                }

                _terminals[id] = live;
                TrackActiveLocked(ticket.Id, id);
            }

            await store.InsertAsync(live.ToRecord(), ct).ConfigureAwait(false);
        }
        catch
        {
            lock (_stateLock)
            {
                _terminals.TryRemove(id, out _);
                UntrackActiveLocked(ticket.Id, id);
            }

            throw;
        }

        // Workspace shells NEVER consume AgentSlotCoordinator slots and NEVER acquire workspace_leases.
        await LaunchShellTerminalAsync(live, plan).ConfigureAwait(false);

        TerminalDescriptor descriptor;
        lock (_stateLock)
        {
            descriptor = ToDescriptorWithResumeLocked(live);
        }

        if (descriptor.Status == TerminalStatus.Failed)
        {
            throw new TerminalException("start_failed", descriptor.ErrorDetail ?? "Could not start the workspace shell.");
        }

        return descriptor;
    }

    public IReadOnlyList<TerminalDescriptor> ListAll(bool includeEnded = true) =>
        ListInternal(projectId: null, ticketId: null, includeEnded, includeHidden: false);

    public IReadOnlyList<TerminalDescriptor> ListForProject(string projectId, bool includeEnded = true) =>
        ListForProjectIncludingHiddenActive(projectId, includeEnded);

    public IReadOnlyList<TerminalDescriptor> ListForTicket(string ticketId, bool includeEnded = true) =>
        ListInternal(projectId: null, ticketId, includeEnded, includeHidden: true);

    internal IReadOnlyList<TerminalDescriptor> ListAllIncludingHiddenActive(bool includeEnded = true) =>
        ListInternal(projectId: null, ticketId: null, includeEnded, includeHidden: true);

    internal IReadOnlyList<TerminalDescriptor> ListForProjectIncludingHiddenActive(string projectId, bool includeEnded = true) =>
        ListInternal(projectId, ticketId: null, includeEnded, includeHidden: true);

    private IReadOnlyList<TerminalDescriptor> ListInternal(string? projectId, string? ticketId, bool includeEnded, bool includeHidden)
    {
        lock (_stateLock)
        {
            return [.. _terminals.Values
                .Where(t => (projectId is null || string.Equals(t.ProjectId, projectId, StringComparison.Ordinal))
                            && (ticketId is null || string.Equals(t.TicketId, ticketId, StringComparison.Ordinal))
                            && (includeEnded || t.IsActive)
                            && (includeHidden ? (t.HiddenAt is null || t.IsActive) : t.HiddenAt is null))
                .OrderBy(t => t.IsActive ? 0 : 1)
                .ThenByDescending(t => t.StartedAt ?? t.CreatedAt)
                .ThenByDescending(t => t.Id, StringComparer.Ordinal)
                .Select(ToDescriptorWithResumeLocked)];
        }
    }

    public TerminalSnapshotDto? GetSnapshot(string terminalId, long? afterOffset = null, int? tailBytes = null)
    {
        if (!_terminals.TryGetValue(terminalId, out var live))
        {
            return null;
        }

        TerminalDescriptor descriptor;
        lock (_stateLock)
        {
            descriptor = ToDescriptorWithResumeLocked(live);
        }

        var effectiveTailBytes = tailBytes is > 0 ? tailBytes : null;
        var slice = live.Scrollback.ReadSince(afterOffset, effectiveTailBytes);
        return new TerminalSnapshotDto(descriptor, slice.Text, slice.StartOffset, slice.EndOffset, slice.Truncated, slice.ModePrefix);
    }

    internal async Task<TerminalSnapshotDto?> GetSnapshotWithHistoryAsync(string terminalId, long? afterOffset, int? tailBytes, CancellationToken ct)
    {
        var snapshot = GetSnapshot(terminalId, afterOffset, tailBytes);
        if (snapshot is not { EndOffset: 0 }
            || !_terminals.TryGetValue(terminalId, out var live)
            || live.Kind == TerminalKind.Shell
            || live.Profile is not null)
        {
            return snapshot;
        }

        // Restored tabs have metadata but no PTY output. Keep redacted transcript text separate
        // from the emulator so escape sequences from the conversation can never be executed.
        var path = resumeAssessor.FindTranscriptPath(live.Provider, live.WorkspacePath, live.CliSessionId, live.CodexHomePath);
        if (path is not null)
        {
            try
            {
                var length = new FileInfo(path).Length;
                var offset = Math.Max(0, length - 2 * 1024 * 1024);
                var batch = await logReader.ReadConversationTurnsAsync(live.Provider, path, offset, ct).ConfigureAwait(false);
                if (offset == 0 || batch.Turns.Count >= 10)
                {
                    return snapshot with { Transcript = batch.Turns.TakeLast(10).ToArray() };
                }

                // A long tool output may hide the preceding conversation. Read in bounded
                // chunks, retaining only ten turns rather than loading the entire log in RAM.
                var turns = new Queue<SessionLogConversationTurn>(10);
                offset = 0;
                while (offset < length)
                {
                    batch = await logReader.ReadConversationTurnsAsync(live.Provider, path, offset, ct).ConfigureAwait(false);
                    if (batch.NewByteOffset <= offset)
                    {
                        break;
                    }

                    foreach (var turn in batch.Turns)
                    {
                        if (turns.Count == 10)
                        {
                            turns.Dequeue();
                        }

                        turns.Enqueue(turn);
                    }

                    offset = batch.NewByteOffset;
                }

                return snapshot with { Transcript = turns.ToArray() };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The CLI may have removed the transcript since resume assessment.
            }
        }

        return snapshot with { Transcript = [] };
    }

    public async Task SendInputAsync(string terminalId, string data, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(data))
        {
            return;
        }

        if (data.Length > 256 * 1024)
        {
            throw new TerminalException("input_too_large", "Input payload is too large.");
        }

        if (!_terminals.TryGetValue(terminalId, out var live))
        {
            throw new TerminalException("not_found", "Terminal not found.");
        }

        ITerminalProcess? process;
        TerminalStatus status;
        lock (_stateLock)
        {
            process = live.Process;
            status = live.Status;
        }

        if (status != TerminalStatus.Running || process is null)
        {
            throw new TerminalException("not_running", "Terminal is not running.");
        }

        live.RecordInput(time.GetUtcNow());

        // D33: terminal input is never logged or stored.
        await process.WriteInputAsync(data, ct).ConfigureAwait(false);
    }

    public Task ResizeAsync(string terminalId, int cols, int rows, CancellationToken ct = default)
    {
        if (!_terminals.TryGetValue(terminalId, out var live))
        {
            throw new TerminalException("not_found", "Terminal not found.");
        }

        var clampedCols = (short)Math.Clamp(cols, 20, 500);
        var clampedRows = (short)Math.Clamp(rows, 5, 200);
        ITerminalProcess? process;
        lock (_stateLock)
        {
            live.Cols = clampedCols;
            live.Rows = clampedRows;
            process = live.Process;
        }

        if (process is not null && !process.HasExited)
        {
            try
            {
                process.Resize(clampedCols, clampedRows);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                log.LogDebug("ResizePseudoConsole for terminal {Terminal}: {Message}", terminalId, ex.Message);
            }
        }

        return Task.CompletedTask;
    }

    public Task<TerminalDescriptor> HandBackAsync(string terminalId, CancellationToken ct = default)
    {
        if (_terminals.TryGetValue(terminalId, out var live) && live.Kind == TerminalKind.Chat)
        {
            throw new TerminalException("invalid_request", "Cannot hand back a chat terminal.");
        }

        return StopByIdAsync(terminalId, "hand_back", handBack: true, ct);
    }

    public Task<TerminalDescriptor> StopAsync(string terminalId, string? reason = null, CancellationToken ct = default) =>
        StopByIdAsync(terminalId, string.IsNullOrWhiteSpace(reason) ? "stopped_by_user" : reason.Trim(), handBack: false, ct);

    /// <summary>
    /// Atomically stops an active terminal, releases its workspace lease, waits briefly for CLI transcript flush,
    /// and returns its resolved <c>cli_session_id</c> so a structured Chat session can resume cleanly without corrupting the log.
    /// </summary>
    internal async Task<TerminalHandoffResult> StopForChatHandoffAsync(string terminalId, string expectedTicketId, CancellationToken ct = default)
    {
        LiveTerminal? live = null;
        TerminalSessionRecord? persisted = null;
        if (!_terminals.TryGetValue(terminalId, out live))
        {
            persisted = await store.GetAsync(terminalId, ct).ConfigureAwait(false);
            if (persisted is null)
            {
                throw new TerminalException("not_found", "Terminal not found.");
            }
        }

        var ticketId = live?.TicketId ?? persisted!.TicketId;
        if (ticketId is null || !string.Equals(ticketId, expectedTicketId, StringComparison.Ordinal))
        {
            throw new TerminalException("invalid_request", "That terminal does not belong to this ticket.");
        }

        var kind = live?.Kind ?? persisted!.Kind;
        if (kind != TerminalKind.Agent)
        {
            throw new TerminalException("invalid_request", kind == TerminalKind.Shell
                ? "Workspace shell terminals cannot be handed off to chat."
                : "This terminal already shows a chat.");
        }

        using var ticketLockReference = _ticketLocks.Rent(ticketId);
        var ticketLock = ticketLockReference.Value;
        await RequestTiming.WaitForLockAsync(ticketLock, ct).ConfigureAwait(false);
        try
        {
            var wasStoppedNow = false;
            if (live is not null && live.IsActive)
            {
                await StopInternalAsync(live, "handed_off_to_chat", handBack: false, ct).ConfigureAwait(false);
                wasStoppedNow = true;
            }

            if (live is not null && wasStoppedNow && live.Provider == ProviderKind.Codex
                && string.IsNullOrWhiteSpace(live.CliSessionId)
                && !string.IsNullOrWhiteSpace(live.CodexHomePath))
            {
                for (var attempt = 0; attempt < 6; attempt++)
                {
                    if (await TryCaptureCodexSessionIdAsync(live, emitEvent: false, ct).ConfigureAwait(false))
                    {
                        break;
                    }

                    await Task.Delay(50, ct).ConfigureAwait(false);
                }
            }

            ProviderKind provider;
            string? profileId;
            string? model;
            string? effort;
            string workspacePath;
            string? codexHomePath;
            string? cliSessionId;
            if (live is not null)
            {
                lock (_stateLock)
                {
                    provider = live.Provider;
                    profileId = live.ProfileId;
                    model = live.Model;
                    effort = live.Effort;
                    workspacePath = live.WorkspacePath;
                    codexHomePath = live.CodexHomePath;
                    cliSessionId = live.CliSessionId;
                }
            }
            else
            {
                provider = persisted!.Provider;
                profileId = persisted.ProfileId;
                model = persisted.Model;
                effort = persisted.Effort;
                workspacePath = persisted.WorkspacePath;
                codexHomePath = persisted.CodexHomePath;
                cliSessionId = persisted.CliSessionId;
            }

            if (wasStoppedNow)
            {
                await WaitForTranscriptFlushAsync(provider, workspacePath, cliSessionId, codexHomePath, ct).ConfigureAwait(false);
            }

            return new TerminalHandoffResult(
                terminalId,
                ticketId,
                provider,
                profileId,
                model,
                effort,
                workspacePath,
                string.IsNullOrWhiteSpace(cliSessionId) ? null : cliSessionId.Trim());
        }
        finally
        {
            ticketLock.Release();
        }
    }

    private async Task WaitForTranscriptFlushAsync(
        ProviderKind provider,
        string workspacePath,
        string? cliSessionId,
        string? codexHomePath,
        CancellationToken ct)
    {
        var transcriptPath = resumeAssessor.FindTranscriptPath(provider, workspacePath, cliSessionId, codexHomePath);
        if (transcriptPath is null)
        {
            await Task.Delay(50, ct).ConfigureAwait(false);
            return;
        }

        long previousLength = -1;
        for (var i = 0; i < 6; i++)
        {
            long currentLength;
            try
            {
                currentLength = new FileInfo(transcriptPath).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                break;
            }

            if (previousLength >= 0 && currentLength == previousLength)
            {
                return;
            }

            previousLength = currentLength;
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    private Task<TerminalDescriptor> StopByIdAsync(string terminalId, string reason, bool handBack, CancellationToken ct)
    {
        if (!_terminals.TryGetValue(terminalId, out var live))
        {
            throw new TerminalException("not_found", "Terminal not found.");
        }

        return StopInternalAsync(live, reason, handBack, ct);
    }

    public Task<TerminalDescriptor?> HideAsync(string terminalId, CancellationToken ct = default) =>
        SetVisibilityAsync(terminalId, Now(), ct);

    public Task<TerminalDescriptor?> ShowAsync(string terminalId, CancellationToken ct = default) =>
        SetVisibilityAsync(terminalId, null, ct);

    private async Task<TerminalDescriptor?> SetVisibilityAsync(string terminalId, long? hiddenAt, CancellationToken ct)
    {
        if (!_terminals.TryGetValue(terminalId, out var live))
        {
            return null;
        }

        using var ticketLockReference = _ticketLocks.Rent(live.TicketId ?? "project:" + live.ProjectId);
        var ticketLock = ticketLockReference.Value;
        await RequestTiming.WaitForLockAsync(ticketLock, ct).ConfigureAwait(false);
        try
        {
            if (!_terminals.ContainsKey(terminalId) || (hiddenAt is null && !live.IsActive))
            {
                return null;
            }

            await store.SetHiddenAsync(terminalId, hiddenAt, ct).ConfigureAwait(false);
            TerminalDescriptor descriptor;
            lock (_stateLock)
            {
                live.HiddenAt = hiddenAt;
                descriptor = ToDescriptorWithResumeLocked(live);
            }

            EmitLifecycle(descriptor, hiddenAt is null ? "shown" : "hidden",
                hiddenAt is null ? "Terminal shown" : live.IsActive ? "Terminal hidden (still running)" : "Terminal hidden");
            return descriptor;
        }
        finally
        {
            ticketLock.Release();
        }
    }

    public async Task<TerminalDescriptor?> DismissAsync(string terminalId, CancellationToken ct = default)
    {
        if (!_terminals.TryGetValue(terminalId, out var live))
        {
            return null;
        }

        if (live.IsActive)
        {
            await StopInternalAsync(live, "dismissed_by_user", ct).ConfigureAwait(false);
        }

        var now = Now();
        TerminalDescriptor descriptor;
        lock (_stateLock)
        {
            live.HiddenAt = now;
            UntrackActiveLocked(live.TicketId, live.Id);
            _terminals.TryRemove(terminalId, out _);
            descriptor = ToDescriptorWithResumeLocked(live);
        }

        // Keep row in SQLite with hidden_at set so cli_session_id history stays resumable via resumable-sessions.
        await store.SetHiddenAsync(terminalId, now, ct).ConfigureAwait(false);
        EmitDismissed(descriptor);
        return descriptor;
    }

    public async Task<IReadOnlyList<ResumableSessionDto>> ListResumableSessionsAsync(string ticketId, CancellationToken ct = default)
    {
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false);
        if (ticket is null)
        {
            throw new TerminalException("not_found", "Ticket not found.");
        }

        var providerSnapshot = await resumeAssessor.RefreshProvidersAsync(ct).ConfigureAwait(false);
        var terminalRows = await store.ListForTicketAsync(ticketId, includeHidden: true, ct).ConfigureAwait(false);
        var workflowSessions = await sessions.ListResumableForTicketAsync(ticketId, ct).ConfigureAwait(false);

        var merged = new List<(long SortAt, ResumableSessionDto Dto)>(terminalRows.Count + workflowSessions.Count);

        foreach (var row in terminalRows)
        {
            if (row.Kind != TerminalKind.Agent)
            {
                continue;
            }

            var cliSessionId = row.CliSessionId;
            if (_terminals.TryGetValue(row.Id, out var liveTerm))
            {
                lock (_stateLock)
                {
                    cliSessionId ??= liveTerm.CliSessionId;
                }
            }

            var isReadOnly = row.Role == TerminalRole.Review || row.PermissionMode == TerminalPermissionMode.ReadOnly;
            string? activeWritable;
            int activeReadOnly;
            lock (_stateLock)
            {
                (activeWritable, activeReadOnly) = GetTicketActiveSummaryLocked(ticketId, excludeTerminalId: row.Id);
            }

            var resume = resumeAssessor.AssessWithSnapshot(
                new ResumeAssessmentInput(
                    row.Provider,
                    row.ProfileId,
                    cliSessionId,
                    row.WorkspacePath,
                    row.CodexHomePath,
                    isReadOnly,
                    SelfTerminalId: row.Id,
                    ActiveWritableTerminalId: activeWritable,
                    ActiveReadOnlyCount: activeReadOnly),
                providerSnapshot);

            var lastLine = await TryReadTerminalLastLineAsync(row, cliSessionId, ct).ConfigureAwait(false);
            var sortAt = row.EndedAt ?? row.StartedAt ?? row.CreatedAt;
            var dto = new ResumableSessionDto(
                row.Id,
                "terminal",
                row.Provider,
                row.Model,
                row.Effort,
                row.Role == TerminalRole.Review ? "review" : "code",
                WorkflowStep: null,
                cliSessionId,
                row.StartedAt ?? row.CreatedAt,
                row.EndedAt,
                lastLine,
                resume);
            merged.Add((sortAt, dto));
        }

        string? currentWritable;
        int currentReadOnly;
        lock (_stateLock)
        {
            (currentWritable, currentReadOnly) = GetTicketActiveSummaryLocked(ticketId);
        }

        foreach (var ws in workflowSessions)
        {
            var isReview = ws.Mode == AgentMode.Review || ws.WorkflowStep == "codeReview";
            var resume = resumeAssessor.AssessWithSnapshot(
                new ResumeAssessmentInput(
                    ws.Provider,
                    ws.ProfileId,
                    ws.CliSessionId,
                    ws.WorkspacePath,
                    CodexHomePath: null,
                    IsReadOnly: isReview,
                    SelfTerminalId: null,
                    ActiveWritableTerminalId: currentWritable,
                    ActiveReadOnlyCount: currentReadOnly),
                providerSnapshot);

            var sortAt = ws.EndedAt ?? ws.StartedAt ?? ws.CreatedAt;
            var dto = new ResumableSessionDto(
                ws.SessionId,
                "workflow",
                ws.Provider,
                ws.Model,
                ws.Effort,
                isReview ? "review" : "code",
                ws.WorkflowStep,
                ws.CliSessionId,
                ws.StartedAt ?? ws.CreatedAt,
                ws.EndedAt,
                ws.LastLine,
                resume);
            merged.Add((sortAt, dto));
        }

        return [.. merged
            .OrderByDescending(x => x.Dto.Source == "terminal" && x.Dto.EndedAt is null)
            .ThenByDescending(x => x.SortAt)
            .ThenByDescending(x => x.Dto.Id, StringComparer.Ordinal)
            .DistinctBy(x => (x.Dto.Provider, Session: string.IsNullOrWhiteSpace(x.Dto.CliSessionId) ? null : x.Dto.CliSessionId,
                Fallback: string.IsNullOrWhiteSpace(x.Dto.CliSessionId) ? x.Dto.Id : null))
            .OrderByDescending(x => x.SortAt)
            .Select(x => x.Dto)];
    }

    public (int Active, int Queued) GetLiveCounts()
    {
        lock (_stateLock)
        {
            var active = 0;
            var queued = 0;
            foreach (var live in _terminals.Values)
            {
                if (live.Kind != TerminalKind.Agent)
                {
                    continue;
                }

                if (live.Status is TerminalStatus.Starting or TerminalStatus.Running)
                {
                    active++;
                }
                else if (live.Status == TerminalStatus.Queued)
                {
                    queued++;
                }
            }

            return (active, queued);
        }
    }

    public bool HasActiveStreamingTerminal()
    {
        bool hasAnyActive;
        lock (_stateLock)
        {
            hasAnyActive = _terminals.Values.Any(live => live.Status is TerminalStatus.Starting or TerminalStatus.Running);
        }

        if (!hasAnyActive)
        {
            return false;
        }

        var lastOutput = Interlocked.Read(ref _lastOutputUtcMs);
        return lastOutput > 0 && Now() - lastOutput < 2_000;
    }

    // ================================================================ queue & launch

    private async Task PumpQueueAsync()
    {
        if (_stopping || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            await RequestTiming.WaitForLockAsync(_queueLock).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            while (!_stopping)
            {
                List<LiveTerminal> queued;
                lock (_stateLock)
                {
                    queued = [.. _terminals.Values
                        .Where(t => t.Kind == TerminalKind.Agent && t.Status == TerminalStatus.Queued)
                        .OrderBy(t => t.CreatedAt)
                        .ThenBy(t => t.Id, StringComparer.Ordinal)];
                }

                if (queued.Count == 0)
                {
                    return;
                }

                var launchedAny = false;
                foreach (var candidate in queued)
                {
                    if (_stopping)
                    {
                        return;
                    }

                    bool alreadyHoldsLease;
                    bool alreadyHoldsSlot;
                    lock (_stateLock)
                    {
                        alreadyHoldsLease = candidate.HoldsWorkspaceLease;
                        alreadyHoldsSlot = candidate.HoldsSlot;
                    }

                    if (!candidate.IsReadOnly && !alreadyHoldsLease)
                    {
                        var leaseHolderId = WorkspaceLeaseHolders.ForTerminal(candidate.Id);
                        var holder = await leases.TryAcquireAsync(candidate.WorkspacePath, "session", leaseHolderId, candidate.TicketId).ConfigureAwait(false);
                        if (holder is not null)
                        {
                            var detail = holder.HolderKind == "verification"
                                ? "Waiting for verification tests to finish."
                                : "Waiting for the workspace: another run is writing in it.";
                            UpdateWaiting(candidate, SessionQueueCodes.WorkspaceBusy, detail);
                            continue;
                        }

                        lock (_stateLock)
                        {
                            candidate.HoldsWorkspaceLease = true;
                        }
                    }

                    if (!alreadyHoldsSlot)
                    {
                        var slotResult = await slots.TryAcquireAsync(candidate.Id, AgentSlotSource.Terminal, candidate.Provider, candidate.IsSubscription)
                            .ConfigureAwait(false);
                        if (!slotResult.Acquired)
                        {
                            if (candidate.HoldsWorkspaceLease)
                            {
                                lock (_stateLock)
                                {
                                    candidate.HoldsWorkspaceLease = false;
                                }

                                await leases.ReleaseAsync(WorkspaceLeaseHolders.ForTerminal(candidate.Id)).ConfigureAwait(false);
                            }

                            var waitCode = slotResult.WaitCode ?? SessionQueueCodes.ConcurrencyLimit;
                            var waitDetail = waitCode == SessionQueueCodes.SubscriptionLimit
                                ? "Waiting for the provider's subscription limit: too many sessions of this provider are running."
                                : "Waiting for a free agent slot: the maximum number of agents is running.";
                            UpdateWaiting(candidate, waitCode, waitDetail);
                            continue;
                        }
                    }

                    lock (_stateLock)
                    {
                        if (candidate.Status != TerminalStatus.Queued)
                        {
                            slots.Release(candidate.Id);
                            if (candidate.HoldsWorkspaceLease)
                            {
                                candidate.HoldsWorkspaceLease = false;
                                _ = leases.ReleaseAsync(WorkspaceLeaseHolders.ForTerminal(candidate.Id));
                            }

                            continue;
                        }

                        candidate.HoldsSlot = true;
                        candidate.Status = TerminalStatus.Starting;
                        candidate.WaitingCode = null;
                        candidate.WaitingDetail = null;
                    }

                    await LaunchTerminalAsync(candidate).ConfigureAwait(false);
                    launchedAny = true;
                }

                if (!launchedAny)
                {
                    return;
                }
            }
        }
        finally
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                _queueLock.Release();
            }
        }
    }

    private async Task LaunchTerminalAsync(LiveTerminal live)
    {
        try
        {
            if (live.Profile is null)
            {
                throw new TerminalException("start_failed", "Resolved provider profile is missing.");
            }

            var access = mcp.Grant(live.Id, live.ProjectId, live.TicketId, StepOf(live), WireOf(live.Provider));
            lock (_stateLock)
            {
                live.HasMcpGrant = true;
                live.McpToken = access.BearerToken;
            }

            var plan = TerminalCommandBuilder.Build(new TerminalCommandInput(
                live.Id,
                live.Profile,
                live.Model,
                live.Effort,
                live.PermissionMode,
                live.IsReadOnly,
                live.CliSessionId,
                access,
                Path.Combine(paths.Runtime, "mcp")));

            lock (_stateLock)
            {
                live.CliSessionId = plan.CliSessionId;
                live.McpConfigPath = plan.McpConfigPath;
            }

            await TryPersistLifecycleAsync(live.Id, TerminalStatus.Starting, plan.CliSessionId, null, null, null, null).ConfigureAwait(false);

            var spec = new ConPtySpec(
                plan.ExecutablePath,
                plan.Arguments,
                live.WorkspacePath,
                "terminal",
                live.Cols,
                live.Rows,
                plan.Environment,
                SessionId: live.Id,
                WorkspaceId: live.TicketId);

            live.OutputFlushTask = Task.Run(() => FlushOutputLoopAsync(live));

            var process = await host.StartAsync(
                spec,
                MetaOf(live),
                bytes => OnProcessOutput(live, bytes),
                exitCode => _ = Task.Run(() => FinishTerminalAsync(live, exitCode, errorDetail: null)),
                CancellationToken.None).ConfigureAwait(false);

            TerminalDescriptor? startedDescriptor = null;
            bool shouldWatchCodex = false;
            lock (_stateLock)
            {
                live.StartedAt = Now();
                if (Volatile.Read(ref live.FinishedFlag) == 0)
                {
                    live.Process = process;
                    live.Status = TerminalStatus.Running;
                    startedDescriptor = ToDescriptorWithResumeLocked(live);
                    shouldWatchCodex = live.Provider == ProviderKind.Codex
                                       && string.IsNullOrWhiteSpace(live.CliSessionId)
                                       && !string.IsNullOrWhiteSpace(live.CodexHomePath);
                }
            }

            if (startedDescriptor is null)
            {
                try
                {
                    await process.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
                {
                    log.LogDebug("Disposing early-exited ConPTY process for terminal {Terminal}: {Type}", live.Id, ex.GetType().Name);
                }

                return;
            }

            await TryPersistLifecycleAsync(
                live.Id,
                TerminalStatus.Running,
                startedDescriptor.CliSessionId,
                startedDescriptor.StartedAt,
                endedAt: null,
                exitCode: null,
                errorDetail: null).ConfigureAwait(false);

            var providerLabel = live.Provider == ProviderKind.Codex ? "Codex" : "Claude Code";
            var summary = live.Role == TerminalRole.Review
                ? $"Opened {providerLabel} review terminal (read-only)"
                : $"Opened {providerLabel} terminal";
            EmitLifecycle(startedDescriptor, "started", summary);

            if (shouldWatchCodex)
            {
                StartCodexSessionWatcher(live);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var detail = redactor.Redact(ex.Message);
            log.LogWarning("Terminal {Terminal} failed to start: {Detail}", live.Id, detail);
            await FinishTerminalAsync(live, exitCode: null, errorDetail: detail).ConfigureAwait(false);
        }
    }

    private async Task LaunchShellTerminalAsync(LiveTerminal live, TerminalCommandPlan plan)
    {
        try
        {
            var spec = new ConPtySpec(
                plan.ExecutablePath,
                plan.Arguments,
                live.WorkspacePath,
                "terminal_shell",
                live.Cols,
                live.Rows,
                plan.Environment,
                SessionId: live.Id,
                WorkspaceId: live.TicketId);

            live.OutputFlushTask = Task.Run(() => FlushOutputLoopAsync(live));

            var process = await host.StartAsync(
                spec,
                MetaOf(live),
                bytes => OnProcessOutput(live, bytes),
                exitCode => _ = Task.Run(() => FinishTerminalAsync(live, exitCode, errorDetail: null)),
                CancellationToken.None).ConfigureAwait(false);

            TerminalDescriptor? startedDescriptor = null;
            lock (_stateLock)
            {
                live.StartedAt = Now();
                if (Volatile.Read(ref live.FinishedFlag) == 0)
                {
                    live.Process = process;
                    live.Status = TerminalStatus.Running;
                    startedDescriptor = ToDescriptorWithResumeLocked(live);
                }
            }

            if (startedDescriptor is null)
            {
                try
                {
                    await process.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
                {
                    log.LogDebug("Disposing early-exited ConPTY process for shell terminal {Terminal}: {Type}", live.Id, ex.GetType().Name);
                }

                return;
            }

            await TryPersistLifecycleAsync(
                live.Id,
                TerminalStatus.Running,
                cliSessionId: null,
                startedDescriptor.StartedAt,
                endedAt: null,
                exitCode: null,
                errorDetail: null).ConfigureAwait(false);

            var shellLabel = string.Equals(live.Model, "pwsh", StringComparison.OrdinalIgnoreCase)
                ? "PowerShell 7"
                : "PowerShell";
            EmitLifecycle(startedDescriptor, "started", $"Opened {shellLabel} workspace shell");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var detail = redactor.Redact(ex.Message);
            log.LogWarning("Shell terminal {Terminal} failed to start: {Detail}", live.Id, detail);
            await FinishTerminalAsync(live, exitCode: null, errorDetail: detail).ConfigureAwait(false);
        }
    }

    // ================================================================ B06 Codex session ID watcher

    private void StartCodexSessionWatcher(LiveTerminal live)
    {
        var cts = new CancellationTokenSource();
        lock (_stateLock)
        {
            if (Volatile.Read(ref live.FinishedFlag) != 0 || !string.IsNullOrWhiteSpace(live.CliSessionId))
            {
                cts.Dispose();
                return;
            }

            live.DiscoveryCts = cts;
            live.DiscoveryTask = Task.Run(() => WatchCodexSessionIdAsync(live, cts.Token), CancellationToken.None);
        }
    }

    private async Task WatchCodexSessionIdAsync(LiveTerminal live, CancellationToken ct)
    {
        var delays = options.CodexDiscoveryDelays is { Count: > 0 } configured
            ? configured
            : [TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)];

        var step = 0;
        try
        {
            while (!ct.IsCancellationRequested && Volatile.Read(ref live.FinishedFlag) == 0 && !_stopping)
            {
                var delay = delays[Math.Min(step, delays.Count - 1)];
                step++;
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }

                if (ct.IsCancellationRequested || Volatile.Read(ref live.FinishedFlag) != 0)
                {
                    return;
                }

                var captured = await TryCaptureCodexSessionIdAsync(live, emitEvent: true, ct).ConfigureAwait(false);
                if (captured)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Terminal exited or host shutting down.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogDebug(ex, "Codex rollout discovery loop stopped for terminal {Terminal}.", live.Id);
        }
    }

    private async Task<bool> TryCaptureCodexSessionIdAsync(LiveTerminal live, bool emitEvent, CancellationToken ct)
    {
        if (live.Provider != ProviderKind.Codex || string.IsNullOrWhiteSpace(live.CodexHomePath))
        {
            return false;
        }

        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(live.CliSessionId))
            {
                return true;
            }
        }

        HashSet<string> ownedIds;
        try
        {
            ownedIds = await store.GetOwnedCliSessionIdsAsync(ProviderKind.Codex, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SqliteException or ObjectDisposedException)
        {
            return false;
        }

        lock (_stateLock)
        {
            foreach (var other in _terminals.Values)
            {
                if (!string.Equals(other.Id, live.Id, StringComparison.Ordinal)
                    && other.Provider == ProviderKind.Codex
                    && !string.IsNullOrWhiteSpace(other.CliSessionId))
                {
                    ownedIds.Add(other.CliSessionId);
                }
            }
        }

        var discovered = SessionLogLocator.DiscoverCodexRolloutSession(
            live.CodexHomePath,
            live.WorkspacePath,
            live.CreatedAt,
            ownedIds);
        if (discovered is null)
        {
            return false;
        }

        var discoveredId = discovered.Value.SessionId;
        TerminalDescriptor? updatedDescriptor;
        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(live.CliSessionId))
            {
                return true;
            }

            // Re-check in-memory terminals under lock so two concurrent terminals never claim the same rollout ID.
            foreach (var other in _terminals.Values)
            {
                if (!string.Equals(other.Id, live.Id, StringComparison.Ordinal)
                    && string.Equals(other.CliSessionId, discoveredId, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            live.CliSessionId = discoveredId;
            updatedDescriptor = ToDescriptorWithResumeLocked(live);
        }

        try
        {
            await store.UpdateCliSessionIdAsync(live.Id, discoveredId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SqliteException or ObjectDisposedException)
        {
            log.LogDebug(ex, "Could not persist discovered Codex session ID for terminal {Terminal}.", live.Id);
        }

        if (emitEvent && updatedDescriptor is not null)
        {
            EmitLifecycle(updatedDescriptor, "session_discovered", "Captured Codex session ID");
        }

        return true;
    }

    // ================================================================ output streaming & stop

    private void OnProcessOutput(LiveTerminal live, ReadOnlyMemory<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return;
        }

        var (chunkStart, chunkEnd) = live.Scrollback.Append(bytes.Span);
        Interlocked.Exchange(ref _lastOutputUtcMs, Now());
        if (live.Output.Append(bytes.Span, chunkStart, chunkEnd))
        {
            live.OutputSignal.Writer.TryWrite(true);
        }
    }

    internal static TimeSpan ComputeFlushDelay(
        int pendingChars,
        TimeSpan flushInterval,
        DateTimeOffset nowUtc,
        DateTimeOffset? lastFlushUtc,
        DateTimeOffset? lastInputUtc)
    {
        if (pendingChars >= ImmediateFlushChars || flushInterval <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        if (lastFlushUtc is null)
        {
            return TimeSpan.Zero;
        }

        var sinceLastFlush = nowUtc - lastFlushUtc.Value;
        if (sinceLastFlush >= flushInterval)
        {
            return TimeSpan.Zero;
        }

        if (lastInputUtc is { } inputAt)
        {
            var sinceInput = nowUtc - inputAt;
            if (sinceInput >= TimeSpan.Zero && sinceInput <= RecentInputWindow)
            {
                return TimeSpan.Zero;
            }
        }

        if (sinceLastFlush < TimeSpan.Zero)
        {
            return flushInterval;
        }

        var remaining = flushInterval - sinceLastFlush;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private async Task FlushOutputLoopAsync(LiveTerminal live)
    {
        DateTimeOffset? lastFlushUtc = null;
        try
        {
            while (await live.OutputSignal.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (live.OutputSignal.Reader.TryRead(out _))
                {
                }

                var delay = ComputeFlushDelay(
                    live.Output.PendingLength,
                    options.OutputFlushInterval,
                    time.GetUtcNow(),
                    lastFlushUtc,
                    live.LastInputUtc);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, time).ConfigureAwait(false);
                }

                var chunk = live.Output.Drain(flushDecoderTail: false);
                if (chunk is not null)
                {
                    lastFlushUtc = time.GetUtcNow();
                    await SendOutputChunkAsync(chunk).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Shutting down.
        }

        var finalChunk = live.Output.Drain(flushDecoderTail: true);
        if (finalChunk is not null)
        {
            await SendOutputChunkAsync(finalChunk).ConfigureAwait(false);
        }
    }

    private async Task SendOutputChunkAsync(TerminalOutputChunk chunk)
    {
        try
        {
            await hub.Clients.Group(AppHub.TerminalGroup(chunk.TerminalId))
                .SendAsync(TerminalEventTypes.OutputMethod, chunk, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // Hub disposed during host shutdown.
        }
    }

    private Task<TerminalDescriptor> StopInternalAsync(LiveTerminal live, string reason, CancellationToken ct) =>
        StopInternalAsync(live, reason, handBack: false, ct);

    private async Task<TerminalDescriptor> StopInternalAsync(LiveTerminal live, string reason, bool handBack, CancellationToken ct)
    {
        ITerminalProcess? process;
        bool wasQueued;
        lock (_stateLock)
        {
            if (!live.IsActive)
            {
                return ToDescriptorWithResumeLocked(live);
            }

            handBack = handBack && live.Kind == TerminalKind.Agent && live.StopReason is null && live.HoldsWorkspaceLease;
            live.StopReason ??= reason;
            wasQueued = live.Status == TerminalStatus.Queued;
            process = live.Process;
        }

        if (wasQueued)
        {
            await FinishTerminalAsync(live, exitCode: null, errorDetail: null).ConfigureAwait(false);
        }
        else if (process is not null)
        {
            await process.KillAsync().ConfigureAwait(false);
        }

        try
        {
            await live.Done.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await FinishTerminalAsync(live, exitCode: process?.ExitCode, errorDetail: null).ConfigureAwait(false);
        }

        if (handBack && live.TicketId is { } handBackTicketId)
        {
            await live.Done.Task.WaitAsync(ct).ConfigureAwait(false);
            await workflow.RunIdleStepAsync(handBackTicketId, ct).ConfigureAwait(false);
        }

        lock (_stateLock)
        {
            return ToDescriptorWithResumeLocked(live);
        }
    }

    private async Task FinishTerminalAsync(LiveTerminal live, int? exitCode, string? errorDetail)
    {
        if (Interlocked.Exchange(ref live.FinishedFlag, 1) == 1)
        {
            return;
        }

        CancellationTokenSource? discoveryCts;
        Task? discoveryTask;
        lock (_stateLock)
        {
            discoveryCts = live.DiscoveryCts;
            live.DiscoveryCts = null;
            discoveryTask = live.DiscoveryTask;
            live.DiscoveryTask = null;
        }

        if (discoveryCts is not null)
        {
            try
            {
                await discoveryCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (discoveryTask is not null)
        {
            try
            {
                await discoveryTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
            }
        }

        discoveryCts?.Dispose();

        // Final best-effort capture for short-lived Codex terminals that exited before the next backoff tick.
        if (live.Kind == TerminalKind.Agent
            && live.Provider == ProviderKind.Codex
            && string.IsNullOrWhiteSpace(live.CliSessionId)
            && !string.IsNullOrWhiteSpace(live.CodexHomePath))
        {
            await TryCaptureCodexSessionIdAsync(live, emitEvent: false, CancellationToken.None).ConfigureAwait(false);
        }

        live.OutputSignal.Writer.TryComplete();
        if (live.OutputFlushTask is { } flushTask)
        {
            try
            {
                await flushTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Best effort flush before closing.
            }
        }

        ITerminalProcess? process;
        string? mcpConfigPath;
        bool hadGrant;
        bool heldLease;
        bool heldSlot;
        string? stopReason;
        TerminalDescriptor descriptor;

        lock (_stateLock)
        {
            process = live.Process;
            live.Process = null;
            mcpConfigPath = live.McpConfigPath;
            live.McpConfigPath = null;
            hadGrant = live.HasMcpGrant;
            live.HasMcpGrant = false;
            heldLease = live.HoldsWorkspaceLease;
            live.HoldsWorkspaceLease = false;
            heldSlot = live.HoldsSlot;
            live.HoldsSlot = false;
            stopReason = live.StopReason;

            live.ExitCode = exitCode;
            live.ErrorDetail = errorDetail;
            live.WaitingCode = null;
            live.WaitingDetail = null;
            live.EndedAt = Now();
            if (live.Kind == TerminalKind.Chat && live.TicketId is not null)
            {
                // The chat keeps the conversation, so an ended screen is only in the way.
                live.HiddenAt = live.EndedAt;
            }

            live.Status = errorDetail is not null
                ? TerminalStatus.Failed
                : string.Equals(stopReason, "app_stopped", StringComparison.Ordinal)
                    ? TerminalStatus.Interrupted
                    : stopReason is not null
                        ? TerminalStatus.Stopped
                        : TerminalStatus.Exited;

            UntrackActiveLocked(live.TicketId, live.Id);
            descriptor = ToDescriptorWithResumeLocked(live);
            TrimEndedHistoryLocked();
        }

        await TryPersistLifecycleAsync(
            live.Id,
            descriptor.Status,
            descriptor.CliSessionId,
            descriptor.StartedAt,
            descriptor.EndedAt,
            descriptor.ExitCode,
            descriptor.ErrorDetail).ConfigureAwait(false);

        if (process is not null)
        {
            try
            {
                await process.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
            {
                log.LogDebug("Disposing ConPTY process for terminal {Terminal}: {Type}", live.Id, ex.GetType().Name);
            }
        }

        if (live.Kind == TerminalKind.Chat)
        {
            await store.SetHiddenAsync(live.Id, descriptor.HiddenAt).ConfigureAwait(false);
            if (_programs.TryRemove(live.Id, out var program))
            {
                program.End(exitCode);
            }
        }

        PrivateFile.Delete(mcpConfigPath);
        if (hadGrant)
        {
            mcp.Revoke(live.Id);
        }

        if (heldLease)
        {
            try
            {
                await leases.ReleaseAsync(WorkspaceLeaseHolders.ForTerminal(live.Id)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                log.LogWarning(ex, "Terminal {Terminal}: failed to release workspace lease.", live.Id);
            }
        }

        if (heldSlot)
        {
            slots.Release(live.Id);
        }

        var (action, summary) = descriptor.Status switch
        {
            TerminalStatus.Failed => ("failed", $"Terminal failed to start: {descriptor.ErrorDetail ?? "unknown error"}"),
            TerminalStatus.Interrupted => ("interrupted", "Terminal interrupted by app shutdown"),
            TerminalStatus.Stopped when stopReason == "hand_back" => ("handed_back", "Handed back to workflow"),
            TerminalStatus.Stopped when stopReason == "replaced" => ("replaced", "Terminal replaced"),
            TerminalStatus.Stopped => ("stopped", "Terminal stopped"),
            _ => ("exited", exitCode is { } code ? $"Terminal exited (code {code})" : "Terminal exited"),
        };
        EmitLifecycle(descriptor, action, summary);
        live.Done.TrySetResult();

        if (!_stopping && live.Kind == TerminalKind.Agent)
        {
            _ = Task.Run(PumpQueueAsync);
        }
    }

    // ================================================================ helpers

    private void TrackActiveLocked(string? ticketId, string terminalId)
    {
        if (ticketId is null)
        {
            return;
        }

        if (!_activeByTicket.TryGetValue(ticketId, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            _activeByTicket[ticketId] = set;
        }

        set.Add(terminalId);
    }

    private void UntrackActiveLocked(string? ticketId, string terminalId)
    {
        if (ticketId is null || !_activeByTicket.TryGetValue(ticketId, out var set))
        {
            return;
        }

        set.Remove(terminalId);
        if (set.Count == 0)
        {
            _activeByTicket.Remove(ticketId);
        }
    }

    private (string? ActiveWritableId, int ActiveReadOnlyCount) GetTicketActiveSummaryLocked(string ticketId, string? excludeTerminalId = null)
    {
        string? writableId = null;
        var readOnlyCount = 0;
        if (_activeByTicket.TryGetValue(ticketId, out var ids))
        {
            foreach (var id in ids)
            {
                if (excludeTerminalId is not null && string.Equals(id, excludeTerminalId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!_terminals.TryGetValue(id, out var live) || !live.IsActive || live.Kind != TerminalKind.Agent)
                {
                    continue;
                }

                if (live.IsReadOnly)
                {
                    readOnlyCount++;
                }
                else
                {
                    writableId ??= live.Id;
                }
            }
        }

        return (writableId, readOnlyCount);
    }

    private int GetTicketActiveShellCountLocked(string ticketId, string? excludeTerminalId = null)
    {
        var count = 0;
        if (_activeByTicket.TryGetValue(ticketId, out var ids))
        {
            foreach (var id in ids)
            {
                if (excludeTerminalId is not null && string.Equals(id, excludeTerminalId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (_terminals.TryGetValue(id, out var live) && live.IsActive && live.Kind == TerminalKind.Shell)
                {
                    count++;
                }
            }
        }

        return count;
    }

    private TerminalDescriptor ToDescriptorWithResumeLocked(LiveTerminal live)
    {
        if (live.Kind != TerminalKind.Agent || live.TicketId is null)
        {
            return live.ToDescriptor(resume: null);
        }

        var (activeWritable, activeReadOnly) = GetTicketActiveSummaryLocked(live.TicketId, excludeTerminalId: live.Id);
        var resume = resumeAssessor.AssessCached(new ResumeAssessmentInput(
            live.Provider,
            live.ProfileId,
            live.CliSessionId,
            live.WorkspacePath,
            live.CodexHomePath,
            live.IsReadOnly,
            SelfTerminalId: live.Id,
            ActiveWritableTerminalId: activeWritable,
            ActiveReadOnlyCount: activeReadOnly));
        return live.ToDescriptor(resume);
    }

    private async Task<string?> TryReadTerminalLastLineAsync(TerminalSessionRecord row, string? cliSessionId, CancellationToken ct)
    {
        var transcriptPath = resumeAssessor.FindTranscriptPath(row.Provider, row.WorkspacePath, cliSessionId, row.CodexHomePath);
        if (transcriptPath is not null)
        {
            try
            {
                var tailer = logReader.CreateTailer(
                    row.Provider,
                    transcriptPath,
                    TerminalStore.PermissionModeDb(row.PermissionMode),
                    row.Model);
                var snapshot = await tailer.PollAsync(ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(snapshot?.LastLine))
                {
                    return snapshot.LastLine;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort transcript preview.
            }
        }

        return string.IsNullOrWhiteSpace(row.ErrorDetail) ? null : redactor.Redact(row.ErrorDetail);
    }

    private async Task TryPersistLifecycleAsync(
        string id,
        TerminalStatus status,
        string? cliSessionId,
        long? startedAt,
        long? endedAt,
        int? exitCode,
        string? errorDetail)
    {
        try
        {
            await store.UpdateLifecycleAsync(id, status, cliSessionId, startedAt, endedAt, exitCode, errorDetail, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SqliteException or ObjectDisposedException)
        {
            log.LogDebug(ex, "Could not persist lifecycle state {Status} for terminal {Terminal}.", status, id);
        }
    }

    private void UpdateWaiting(LiveTerminal live, string code, string detail)
    {
        TerminalDescriptor? changed;
        lock (_stateLock)
        {
            if (live.Status != TerminalStatus.Queued || (live.WaitingCode == code && live.WaitingDetail == detail))
            {
                return;
            }

            live.WaitingCode = code;
            live.WaitingDetail = detail;
            changed = ToDescriptorWithResumeLocked(live);
        }

        EmitLifecycle(changed, "queued", detail);
    }

    private void EmitLifecycle(TerminalDescriptor descriptor, string action, string summary)
    {
        realtime.Enqueue(EventEnvelope.Create(
            TerminalEventTypes.Changed,
            new
            {
                terminal = descriptor,
                action,
                summary,
            },
            descriptor.ProjectId,
            descriptor.TicketId,
            descriptor.TerminalId,
            at: time.GetUtcNow()));
        Changed?.Invoke(descriptor);
    }

    private void EmitDismissed(TerminalDescriptor descriptor)
    {
        const string summary = "Terminal closed";
        var now = time.GetUtcNow();
        realtime.Enqueue(EventEnvelope.Create(
            TerminalEventTypes.Changed,
            new
            {
                terminal = descriptor,
                action = "dismissed",
                summary,
            },
            descriptor.ProjectId,
            descriptor.TicketId,
            descriptor.TerminalId,
            at: now));
        realtime.Enqueue(EventEnvelope.Create(
            TerminalEventTypes.Dismissed,
            new
            {
                terminalId = descriptor.TerminalId,
                ticketId = descriptor.TicketId,
                terminal = descriptor,
                action = "dismissed",
                summary,
            },
            descriptor.ProjectId,
            descriptor.TicketId,
            descriptor.TerminalId,
            at: now));
        Changed?.Invoke(descriptor);
    }

    private void TrimEndedHistoryLocked()
    {
        var max = Math.Max(10, options.MaxEndedHistory);
        var ended = _terminals.Values
            .Where(t => !t.IsActive)
            .OrderByDescending(t => t.EndedAt ?? t.CreatedAt)
            .Skip(max)
            .ToList();
        foreach (var stale in ended)
        {
            _terminals.TryRemove(stale.Id, out _);
        }
    }

    private async Task<ProviderKind> ResolveDefaultProviderAsync(
        ProviderKind? requestedProvider,
        SessionResumeInfo? resumeInfo,
        WorkflowDto? workflowInfo,
        ProjectWorkflowDefaultsDto? projectDefaults,
        bool isReview,
        CancellationToken ct)
    {
        if (resumeInfo is not null)
        {
            return resumeInfo.Provider;
        }

        if (requestedProvider is { } explicitProvider)
        {
            return explicitProvider;
        }

        var candidate = isReview
            ? workflowInfo?.ReviewProvider ?? workflowInfo?.CodeProvider ?? projectDefaults?.ReviewProvider ?? projectDefaults?.CodeProvider
            : workflowInfo?.CodeProvider ?? projectDefaults?.CodeProvider;

        if (candidate is ProviderKind.ClaudeCode or ProviderKind.Codex)
        {
            return candidate.Value;
        }

        // Interactive ConPTY terminals support Claude Code and Codex; if no provider was explicitly specified
        // (or the ticket uses a non-terminal provider), prefer the first ready terminal-capable provider.
        try
        {
            var all = await providers.ListAsync(ct).ConfigureAwait(false);
            var ready = all.FirstOrDefault(p => p.Kind is ProviderKind.ClaudeCode or ProviderKind.Codex
                                                && p.Installed
                                                && p.Auth.State == AuthState.LoggedIn);
            if (ready is not null)
            {
                return ready.Kind;
            }

            var installed = all.FirstOrDefault(p => p.Kind is ProviderKind.ClaudeCode or ProviderKind.Codex && p.Installed);
            if (installed is not null)
            {
                return installed.Kind;
            }
        }
        catch (ProviderException)
        {
            // Fall through to candidate/ClaudeCode default.
        }

        return candidate ?? ProviderKind.ClaudeCode;
    }

    private static string? ResolveDefaultProfileId(ProviderKind provider, ProjectWorkflowDefaultsDto? projectDefaults, bool isReview)
    {
        if (projectDefaults is null)
        {
            return null;
        }

        if (isReview && projectDefaults.ReviewProvider == provider)
        {
            return projectDefaults.ReviewProfileId;
        }

        if (projectDefaults.CodeProvider == provider)
        {
            return projectDefaults.CodeProfileId;
        }

        return null;
    }

    private static string? ResolveDefaultModel(
        string? requestedModel,
        SessionResumeInfo? resumeInfo,
        WorkflowDto? workflowInfo,
        ProviderKind provider,
        bool isReview)
    {
        if (!string.IsNullOrWhiteSpace(requestedModel))
        {
            return requestedModel.Trim();
        }

        if (!string.IsNullOrWhiteSpace(resumeInfo?.Model))
        {
            return resumeInfo.Model.Trim();
        }

        if (workflowInfo is null)
        {
            return null;
        }

        if (isReview)
        {
            var reviewProvider = workflowInfo.ReviewProvider ?? workflowInfo.CodeProvider;
            if (reviewProvider == provider)
            {
                var reviewModel = workflowInfo.ReviewProvider is not null || workflowInfo.ReviewModel is not null
                    ? workflowInfo.ReviewModel
                    : workflowInfo.CodeModel;
                return string.IsNullOrWhiteSpace(reviewModel) ? null : reviewModel.Trim();
            }

            return null;
        }

        if (workflowInfo.CodeProvider == provider && !string.IsNullOrWhiteSpace(workflowInfo.CodeModel))
        {
            return workflowInfo.CodeModel.Trim();
        }

        return null;
    }

    private static string? ResolveDefaultEffort(
        string? requestedEffort,
        SessionResumeInfo? resumeInfo,
        WorkflowDto? workflowInfo,
        ProviderKind provider,
        bool isReview)
    {
        if (!string.IsNullOrWhiteSpace(requestedEffort))
        {
            return requestedEffort.Trim();
        }

        if (!string.IsNullOrWhiteSpace(resumeInfo?.Effort))
        {
            return resumeInfo.Effort.Trim();
        }

        if (workflowInfo is null)
        {
            return null;
        }

        string? candidate = null;
        if (isReview)
        {
            var reviewProvider = workflowInfo.ReviewProvider ?? workflowInfo.CodeProvider;
            if (reviewProvider == provider)
            {
                candidate = workflowInfo.ReviewProvider is not null || workflowInfo.ReviewModel is not null
                    ? workflowInfo.ReviewEffort
                    : workflowInfo.ReviewEffort ?? workflowInfo.CodeEffort;
            }
        }
        else if (workflowInfo.CodeProvider == provider)
        {
            candidate = workflowInfo.CodeEffort;
        }

        var trimmed = candidate?.Trim();
        return EffortLevels.IsValid(trimmed) ? trimmed : null;
    }

    private async Task<string> ResolveWorkspacePathAsync(
        TicketDetailDto ticket,
        SessionResumeInfo? resumeInfo,
        WorkflowDto? workflowInfo,
        CancellationToken ct)
    {
        if (resumeInfo is not null && !string.IsNullOrWhiteSpace(resumeInfo.WorkspacePath))
        {
            return resumeInfo.WorkspacePath;
        }

        if (workflowInfo is not null && !string.IsNullOrWhiteSpace(workflowInfo.WorkspacePath))
        {
            return workflowInfo.WorkspacePath;
        }

        foreach (var lookup in workspaceLookups)
        {
            var resolved = await lookup.FindWorkspacePathAsync(ticket.Id, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return resolved;
            }
        }

        var project = await projects.GetAsync(ticket.ProjectId, ct).ConfigureAwait(false)
                      ?? throw new TerminalException("not_found", "The ticket's project no longer exists.");
        return project.RepoPath;
    }

    private async Task<string?> CheckSubscriptionQuotaLimitAsync(ProviderKind provider, string profileId, CancellationToken ct)
    {
        IReadOnlyList<ProviderStatusDto> all;
        try
        {
            all = await providers.ListAsync(ct).ConfigureAwait(false);
        }
        catch (ProviderException)
        {
            return null;
        }

        var status = all.FirstOrDefault(p => p.Kind == provider);
        if (status?.Quota is not { Limited: true, ResetsAt: { } resetsAt } || resetsAt <= Now())
        {
            return null;
        }

        var profile = status.Profiles.FirstOrDefault(p => p.Id == profileId) ?? status.Profiles.FirstOrDefault(p => p.IsDefault);
        if (profile is null || profile.AuthMode != ProfileAuthMode.Subscription)
        {
            return null;
        }

        var at = DateTimeOffset.FromUnixTimeMilliseconds(resetsAt).ToLocalTime();
        return $"The {status.DisplayName} usage limit is reached until {at:yyyy-MM-dd HH:mm}. Retry after the limit resets.";
    }

    private static string ValidateWorkspaceDirectory(string workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath))
        {
            throw new TerminalException("workspace_missing", "The ticket workspace path is missing.");
        }

        string fullPath;
        try
        {
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspacePath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new TerminalException("workspace_missing", "The workspace path is not valid: " + workspacePath);
        }

        if (!Path.IsPathFullyQualified(fullPath) || !Directory.Exists(fullPath))
        {
            throw new TerminalException("workspace_missing", "The workspace folder does not exist: " + fullPath);
        }

        return fullPath;
    }

    private static bool PathsEqual(string a, string b)
    {
        try
        {
            var normA = Path.TrimEndingDirectorySeparator(Path.GetFullPath(a));
            var normB = Path.TrimEndingDirectorySeparator(Path.GetFullPath(b));
            return string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }

    private long Now() => time.GetUtcNow().ToUnixTimeMilliseconds();
}
