using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Realtime;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Infrastructure.Windows;
using KanbanShift.Modules.McpProxy.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Terminals.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.AspNetCore.SignalR;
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
}

/// <summary>
/// Manages interactive ConPTY terminal sessions: launch/resume official provider CLIs, ~2 MB in-memory scrollback,
/// scoped SignalR output streaming, MCP proxy grants, D17/D33 workspace writer lease and shared parallel slot limits.
/// </summary>
internal sealed class TerminalManager(
    ConPtyLauncher conPtyLauncher,
    IProviderRegistry providers,
    IAgentMcpProxy mcp,
    ITickets tickets,
    IProjectsFacade projects,
    ISessions sessions,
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
    ILogger<TerminalManager> log) : ITerminalsModule, ITerminalHubHandler, ITicketRemovalHook, IHostedService, IDisposable
{
    private const int ImmediateFlushChars = 32 * 1024;
    internal static readonly TimeSpan RecentInputWindow = TimeSpan.FromMilliseconds(250);
    private static readonly Encoding Utf8Safe = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly ConcurrentDictionary<string, LiveTerminal> _terminals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _activeByTicket = new(StringComparer.Ordinal);
    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _queueLock = new(1, 1);
    private Action? _onCapacityChanged;
    private Action? _onLeaseReleased;
    private volatile bool _stopping;
    private int _disposed;

    public event Action<TerminalDescriptor>? Changed;

    private sealed class LiveTerminal
    {
        public LiveTerminal(
            string id,
            string projectId,
            string ticketId,
            string ticketKey,
            ResolvedProfile profile,
            string? model,
            string? effort,
            TerminalRole role,
            bool isReadOnly,
            TerminalPermissionMode permissionMode,
            string? cliSessionId,
            string? resumedFromSessionId,
            string workspacePath,
            short cols,
            short rows,
            long createdAt,
            int scrollbackCapacityBytes)
        {
            Id = id;
            ProjectId = projectId;
            TicketId = ticketId;
            TicketKey = ticketKey;
            Profile = profile;
            Model = model;
            Effort = effort;
            Role = role;
            IsReadOnly = isReadOnly;
            PermissionMode = permissionMode;
            CliSessionId = cliSessionId;
            ResumedFromSessionId = resumedFromSessionId;
            WorkspacePath = workspacePath;
            CodexHomePath = profile.Kind == ProviderKind.Codex ? profile.CodexHome : null;
            Cols = cols;
            Rows = rows;
            CreatedAt = createdAt;
            Scrollback = new ScrollbackRingBuffer(scrollbackCapacityBytes);
        }

        public string Id { get; }
        public string ProjectId { get; }
        public string TicketId { get; }
        public string TicketKey { get; }
        public ResolvedProfile Profile { get; }
        public ProviderKind Provider => Profile.Kind;
        public bool IsSubscription => Profile.AuthMode != ProfileAuthMode.ApiKey;
        public string? Model { get; }
        public string? Effort { get; }
        public TerminalRole Role { get; }
        public bool IsReadOnly { get; }
        public TerminalPermissionMode PermissionMode { get; }
        public string? CliSessionId { get; set; }
        public string? ResumedFromSessionId { get; }
        public string WorkspacePath { get; }
        public string? CodexHomePath { get; }
        public short Cols { get; set; }
        public short Rows { get; set; }
        public long CreatedAt { get; }
        public long? StartedAt { get; set; }
        public long? EndedAt { get; set; }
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
        public ConPtyProcess? Process { get; set; }
        public ScrollbackRingBuffer Scrollback { get; }
        public Lock OutputLock { get; } = new();
        public StringBuilder PendingOutput { get; } = new();
        public long PendingStartOffset { get; set; } = -1;
        public long PendingEndOffset { get; set; }
        private readonly byte[] _utf8Tail = new byte[3];
        private int _utf8TailLength;
        private long _lastRawEndOffset;
        private long _lastInputUtcTicks;
        public Channel<bool> OutputSignal { get; } = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
        });
        public Task? OutputFlushTask { get; set; }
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

        public TerminalDescriptor ToDescriptor() => new(
            Id,
            ProjectId,
            TicketId,
            TicketKey,
            Provider,
            Profile.ProfileId,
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
            EndedAt);

        public bool AppendUtf8Output(ReadOnlySpan<byte> bytes, long chunkStart, long chunkEnd)
        {
            lock (OutputLock)
            {
                _lastRawEndOffset = chunkEnd;
                var prevTailLength = _utf8TailLength;
                var totalLength = prevTailLength + bytes.Length;
                byte[]? rentedBytes = null;
                ReadOnlySpan<byte> combined;
                if (prevTailLength == 0)
                {
                    combined = bytes;
                }
                else
                {
                    rentedBytes = ArrayPool<byte>.Shared.Rent(totalLength);
                    _utf8Tail.AsSpan(0, prevTailLength).CopyTo(rentedBytes);
                    bytes.CopyTo(rentedBytes.AsSpan(prevTailLength));
                    combined = rentedBytes.AsSpan(0, totalLength);
                }

                try
                {
                    var newTailLength = ScrollbackRingBuffer.CountTrailingIncompleteUtf8Bytes(combined);
                    var completeLength = combined.Length - newTailLength;
                    if (newTailLength > 0)
                    {
                        combined[completeLength..].CopyTo(_utf8Tail);
                    }

                    _utf8TailLength = newTailLength;
                    if (completeLength <= 0)
                    {
                        return false;
                    }

                    var completeBytes = combined[..completeLength];
                    var maxChars = Utf8Safe.GetMaxCharCount(completeLength);
                    var rentedChars = ArrayPool<char>.Shared.Rent(maxChars);
                    try
                    {
                        var charCount = Utf8Safe.GetChars(completeBytes, rentedChars);
                        if (charCount <= 0)
                        {
                            return false;
                        }

                        var validStart = chunkStart - prevTailLength;
                        var validEnd = chunkEnd - newTailLength;
                        if (PendingStartOffset < 0)
                        {
                            PendingStartOffset = validStart;
                        }

                        PendingOutput.Append(rentedChars, 0, charCount);
                        PendingEndOffset = validEnd;
                        return true;
                    }
                    finally
                    {
                        ArrayPool<char>.Shared.Return(rentedChars);
                    }
                }
                finally
                {
                    if (rentedBytes is not null)
                    {
                        ArrayPool<byte>.Shared.Return(rentedBytes);
                    }
                }
            }
        }

        public TerminalOutputChunk? DrainPendingOutput(bool flushDecoderTail)
        {
            lock (OutputLock)
            {
                if (flushDecoderTail && _utf8TailLength > 0)
                {
                    var tailText = Utf8Safe.GetString(_utf8Tail, 0, _utf8TailLength);
                    if (tailText.Length > 0)
                    {
                        if (PendingStartOffset < 0)
                        {
                            PendingStartOffset = _lastRawEndOffset - _utf8TailLength;
                        }

                        PendingOutput.Append(tailText);
                        PendingEndOffset = _lastRawEndOffset;
                    }

                    _utf8TailLength = 0;
                }

                if (PendingOutput.Length == 0)
                {
                    return null;
                }

                var data = PendingOutput.ToString();
                var start = PendingStartOffset < 0 ? 0 : PendingStartOffset;
                var end = PendingEndOffset;
                PendingOutput.Clear();
                PendingStartOffset = -1;
                return new TerminalOutputChunk(Id, data, start, end);
            }
        }
    }

    // ================================================================ hosted service

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _onCapacityChanged = () => _ = Task.Run(PumpQueueAsync);
        _onLeaseReleased = () => _ = Task.Run(PumpQueueAsync);
        slots.CapacityChanged += _onCapacityChanged;
        leases.Released += _onLeaseReleased;
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping = true;
        UnsubscribeEvents();

        var active = _terminals.Values.Where(t => t.IsActive).ToList();
        var tasks = active.Select(t => StopInternalAsync(t, "app_stopped", cancellationToken));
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
        LiveTerminal? active = null;
        lock (_stateLock)
        {
            if (_activeByTicket.TryGetValue(ticketId, out var id))
            {
                _terminals.TryGetValue(id, out active);
            }
        }

        if (active is not null)
        {
            await StopInternalAsync(active, "ticket_removed", ct).ConfigureAwait(false);
        }
    }

    // ================================================================ ITerminalsModule facade

    public async Task<TerminalDescriptor> StartAsync(string ticketId, StartTerminalRequest request, CancellationToken ct = default)
    {
        if (_stopping)
        {
            throw new TerminalException("shutting_down", "KanbanShift is shutting down.");
        }

        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false)
                     ?? throw new TerminalException("not_found", "Ticket not found.");

        SessionResumeInfo? resumeInfo = null;
        if (!string.IsNullOrWhiteSpace(request.ResumeSessionId))
        {
            resumeInfo = await sessions.GetResumeInfoAsync(request.ResumeSessionId.Trim(), ct).ConfigureAwait(false)
                         ?? throw new TerminalException("session_not_found", "Session to resume was not found.");
            if (resumeInfo.TicketId is not null && !string.Equals(resumeInfo.TicketId, ticket.Id, StringComparison.Ordinal))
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
                             && (resumeInfo.Mode == AgentMode.Review || resumeInfo.WorkflowStep is "planReview" or "codeReview");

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

        var workflowInfo = await workflow.GetAsync(ticket.Id, ct).ConfigureAwait(false);
        var provider = resumeInfo?.Provider ?? request.Provider ?? workflowInfo?.CodeProvider ?? ProviderKind.ClaudeCode;
        var profileId = request.ProfileId ?? resumeInfo?.ProfileId;
        var model = string.IsNullOrWhiteSpace(request.Model) ? resumeInfo?.Model : request.Model.Trim();
        var effort = string.IsNullOrWhiteSpace(request.Effort) ? resumeInfo?.Effort : request.Effort.Trim();
        var cliSessionId = resumeInfo?.CliSessionId ?? (string.IsNullOrWhiteSpace(request.CliSessionId) ? null : request.CliSessionId.Trim());

        TerminalRole role;
        bool isReadOnly;
        TerminalPermissionMode permissionMode;
        if (isReviewResume || request.Role == TerminalRole.Review)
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

        if (profile.AuthMode == ProfileAuthMode.Subscription)
        {
            var quotaError = await CheckSubscriptionQuotaLimitAsync(provider, profile.ProfileId, ct).ConfigureAwait(false);
            if (quotaError is not null)
            {
                throw new TerminalException("rate_limited", quotaError);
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
            profile,
            effectiveModel,
            effort,
            role,
            isReadOnly,
            permissionMode,
            cliSessionId,
            resumeInfo?.SessionId,
            workspacePath,
            cols,
            rows,
            Now(),
            options.ScrollbackCapacityBytes);

        lock (_stateLock)
        {
            if (_activeByTicket.TryGetValue(ticket.Id, out var existingId)
                && _terminals.TryGetValue(existingId, out var existing)
                && existing.IsActive)
            {
                throw new TerminalException("terminal_already_open", "This ticket already has an active terminal.", existingId);
            }

            _terminals[id] = live;
            _activeByTicket[ticket.Id] = id;
        }

        await PumpQueueAsync().ConfigureAwait(false);

        TerminalDescriptor descriptor;
        lock (_stateLock)
        {
            descriptor = live.ToDescriptor();
        }

        if (descriptor.Status == TerminalStatus.Failed)
        {
            throw new TerminalException("start_failed", descriptor.ErrorDetail ?? "Could not start the terminal.");
        }

        return descriptor;
    }

    public IReadOnlyList<TerminalDescriptor> ListAll(bool includeEnded = true)
    {
        lock (_stateLock)
        {
            return [.. _terminals.Values
                .Where(t => includeEnded || t.IsActive)
                .OrderBy(t => t.IsActive ? 0 : 1)
                .ThenByDescending(t => t.StartedAt ?? t.CreatedAt)
                .ThenByDescending(t => t.Id, StringComparer.Ordinal)
                .Select(t => t.ToDescriptor())];
        }
    }

    public IReadOnlyList<TerminalDescriptor> ListForProject(string projectId, bool includeEnded = true)
    {
        lock (_stateLock)
        {
            return [.. _terminals.Values
                .Where(t => string.Equals(t.ProjectId, projectId, StringComparison.Ordinal) && (includeEnded || t.IsActive))
                .OrderBy(t => t.IsActive ? 0 : 1)
                .ThenByDescending(t => t.StartedAt ?? t.CreatedAt)
                .ThenByDescending(t => t.Id, StringComparer.Ordinal)
                .Select(t => t.ToDescriptor())];
        }
    }

    public IReadOnlyList<TerminalDescriptor> ListForTicket(string ticketId, bool includeEnded = true)
    {
        lock (_stateLock)
        {
            return [.. _terminals.Values
                .Where(t => string.Equals(t.TicketId, ticketId, StringComparison.Ordinal) && (includeEnded || t.IsActive))
                .OrderBy(t => t.IsActive ? 0 : 1)
                .ThenByDescending(t => t.StartedAt ?? t.CreatedAt)
                .ThenByDescending(t => t.Id, StringComparer.Ordinal)
                .Select(t => t.ToDescriptor())];
        }
    }

    public TerminalDescriptor? GetTerminal(string terminalId)
    {
        lock (_stateLock)
        {
            return _terminals.TryGetValue(terminalId, out var live) ? live.ToDescriptor() : null;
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
            descriptor = live.ToDescriptor();
        }

        var effectiveTailBytes = tailBytes is > 0 ? tailBytes : null;
        var (text, startOffset, endOffset, truncated) = live.Scrollback.ReadSince(afterOffset, effectiveTailBytes);
        return new TerminalSnapshotDto(descriptor, text, startOffset, endOffset, truncated);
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

        ConPtyProcess? process;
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
        ConPtyProcess? process;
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

    public async Task<TerminalDescriptor> StopAsync(string terminalId, string? reason = null, CancellationToken ct = default)
    {
        if (!_terminals.TryGetValue(terminalId, out var live))
        {
            throw new TerminalException("not_found", "Terminal not found.");
        }

        return await StopInternalAsync(live, string.IsNullOrWhiteSpace(reason) ? "stopped_by_user" : reason.Trim(), ct).ConfigureAwait(false);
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

        TerminalDescriptor descriptor;
        lock (_stateLock)
        {
            if (_activeByTicket.TryGetValue(live.TicketId, out var activeId)
                && string.Equals(activeId, live.Id, StringComparison.Ordinal))
            {
                _activeByTicket.Remove(live.TicketId);
            }

            _terminals.TryRemove(terminalId, out _);
            descriptor = live.ToDescriptor();
        }

        EmitDismissed(descriptor);
        return descriptor;
    }

    public (int Active, int Queued) GetLiveCounts()
    {
        lock (_stateLock)
        {
            var active = 0;
            var queued = 0;
            foreach (var live in _terminals.Values)
            {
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

    // ================================================================ queue & launch

    private async Task PumpQueueAsync()
    {
        if (_stopping || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            await _queueLock.WaitAsync().ConfigureAwait(false);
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
                        .Where(t => t.Status == TerminalStatus.Queued)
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

                    if (!candidate.IsReadOnly)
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
            var providerWire = live.Provider == ProviderKind.Codex ? "codex" : "claudeCode";
            var stepTag = live.Role == TerminalRole.Review ? "terminal_review" : "terminal";
            var access = mcp.Grant(live.Id, live.ProjectId, live.TicketId, stepTag, providerWire);
            lock (_stateLock)
            {
                live.HasMcpGrant = true;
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

            var process = await conPtyLauncher.StartAsync(
                spec,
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
                    startedDescriptor = live.ToDescriptor();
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

            var providerLabel = live.Provider == ProviderKind.Codex ? "Codex" : "Claude Code";
            var summary = live.Role == TerminalRole.Review
                ? $"Opened {providerLabel} review terminal (read-only)"
                : $"Opened {providerLabel} terminal";
            EmitLifecycle(startedDescriptor, "started", summary);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var detail = redactor.Redact(ex.Message);
            log.LogWarning("Terminal {Terminal} failed to start: {Detail}", live.Id, detail);
            await FinishTerminalAsync(live, exitCode: null, errorDetail: detail).ConfigureAwait(false);
        }
    }

    private void OnProcessOutput(LiveTerminal live, ReadOnlyMemory<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return;
        }

        var (chunkStart, chunkEnd) = live.Scrollback.Append(bytes.Span);
        if (live.AppendUtf8Output(bytes.Span, chunkStart, chunkEnd))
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

                var pendingLength = 0;
                lock (live.OutputLock)
                {
                    pendingLength = live.PendingOutput.Length;
                }

                var delay = ComputeFlushDelay(
                    pendingLength,
                    options.OutputFlushInterval,
                    time.GetUtcNow(),
                    lastFlushUtc,
                    live.LastInputUtc);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, time).ConfigureAwait(false);
                }

                var chunk = live.DrainPendingOutput(flushDecoderTail: false);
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

        var finalChunk = live.DrainPendingOutput(flushDecoderTail: true);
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

    private async Task<TerminalDescriptor> StopInternalAsync(LiveTerminal live, string reason, CancellationToken ct)
    {
        ConPtyProcess? process = null;
        var wasQueued = false;
        lock (_stateLock)
        {
            if (!live.IsActive)
            {
                return live.ToDescriptor();
            }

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

        lock (_stateLock)
        {
            return live.ToDescriptor();
        }
    }

    private async Task FinishTerminalAsync(LiveTerminal live, int? exitCode, string? errorDetail)
    {
        if (Interlocked.Exchange(ref live.FinishedFlag, 1) == 1)
        {
            return;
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

        ConPtyProcess? process;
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
            live.Status = errorDetail is not null
                ? TerminalStatus.Failed
                : stopReason is not null
                    ? TerminalStatus.Stopped
                    : TerminalStatus.Exited;

            if (_activeByTicket.TryGetValue(live.TicketId, out var currentActive)
                && string.Equals(currentActive, live.Id, StringComparison.Ordinal))
            {
                _activeByTicket.Remove(live.TicketId);
            }

            descriptor = live.ToDescriptor();
            TrimEndedHistoryLocked();
        }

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
            TerminalStatus.Stopped when stopReason == "hand_back" => ("handed_back", "Handed back to workflow"),
            TerminalStatus.Stopped => ("stopped", "Terminal stopped"),
            _ => ("exited", exitCode is { } code ? $"Terminal exited (code {code})" : "Terminal exited"),
        };
        EmitLifecycle(descriptor, action, summary);
        live.Done.TrySetResult();

        if (!_stopping)
        {
            _ = Task.Run(PumpQueueAsync);
        }
    }

    private void UpdateWaiting(LiveTerminal live, string code, string detail)
    {
        TerminalDescriptor? changed = null;
        lock (_stateLock)
        {
            if (live.Status != TerminalStatus.Queued || (live.WaitingCode == code && live.WaitingDetail == detail))
            {
                return;
            }

            live.WaitingCode = code;
            live.WaitingDetail = detail;
            changed = live.ToDescriptor();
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

    private long Now() => time.GetUtcNow().ToUnixTimeMilliseconds();
}
