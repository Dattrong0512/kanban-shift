using System.Collections.Concurrent;
using System.Text.Json;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Terminals.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Memory;

public sealed class ConversationIndexerOptions
{
    /// <summary>Interval between throttled background backfill passes.</summary>
    public TimeSpan BackfillInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Maximum number of workflow sessions or terminals processed per backfill pass.</summary>
    public int BackfillBatchSize { get; set; } = 5;

    /// <summary>Optional override for <c>%USERPROFILE%\.claude\projects</c> (used in automated tests).</summary>
    public string? ClaudeProjectsRoot { get; set; }
}

/// <summary>
/// Incrementally indexes structured workflow sessions (via <see cref="ISessions"/>) and interactive terminal transcripts
/// (via <see cref="ISessionLogReader"/>) into <see cref="ConversationStore"/>. Yields background backfill whenever
/// any terminal is actively streaming (Q1, D21, D22).
/// </summary>
internal sealed class ConversationIndexer(
    ConversationStore store,
    ISessions sessions,
    ISessionLogReader logReader,
    ITickets tickets,
    ITerminalsModule terminals,
    SecretRedactor redactor,
    ConversationIndexerOptions options,
    ILogger<ConversationIndexer> log) : BackgroundService, IEventHandler
{
    private const int MaxToolSummaryLength = 240;

    private readonly ConcurrentQueue<string> _pendingSessions = new();
    private readonly ConcurrentQueue<TerminalDescriptor> _pendingTerminals = new();
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private Action<TerminalDescriptor>? _subscribedHandler;

    public bool CanHandle(string eventType) =>
        eventType is SessionEventTypes.TurnCompleted or SessionEventTypes.Changed or ProjectEvents.Removed;

    public async Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        if (envelope.Type == ProjectEvents.Removed)
        {
            if (!string.IsNullOrWhiteSpace(envelope.ProjectId))
            {
                await store.OnProjectRemovedAsync(envelope.ProjectId, ct).ConfigureAwait(false);
            }

            return;
        }

        var sessionId = envelope.SessionId;
        if (string.IsNullOrWhiteSpace(sessionId)
            && envelope.Payload.ValueKind == JsonValueKind.Object
            && envelope.Payload.TryGetProperty("sessionId", out var sid)
            && sid.ValueKind == JsonValueKind.String)
        {
            sessionId = sid.GetString();
        }

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        if (envelope.Type == SessionEventTypes.Changed)
        {
            var status = envelope.Payload.ValueKind == JsonValueKind.Object
                && envelope.Payload.TryGetProperty("status", out var statusProp)
                && statusProp.ValueKind == JsonValueKind.String
                ? statusProp.GetString()
                : null;
            if (status is not ("completed" or "failed" or "cancelled" or "interrupted" or "idle"))
            {
                return;
            }
        }

        EnqueueSession(sessionId);
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _subscribedHandler = OnTerminalChanged;
        terminals.Changed += _subscribedHandler;
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_subscribedHandler is not null)
        {
            terminals.Changed -= _subscribedHandler;
            _subscribedHandler = null;
        }

        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    public override void Dispose()
    {
        _signal.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.BackfillInterval > TimeSpan.Zero ? options.BackfillInterval : TimeSpan.FromSeconds(10);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DrainQueuedAsync(stoppingToken).ConfigureAwait(false);
                if (!terminals.HasActiveStreamingTerminal())
                {
                    await RunBackfillStepAsync(stoppingToken).ConfigureAwait(false);
                }

                await _signal.WaitAsync(interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogDebug(ex, "Conversation indexing iteration failed.");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    internal void EnqueueSession(string sessionId)
    {
        _pendingSessions.Enqueue(sessionId);
        ReleaseSignal();
    }

    internal async Task<bool> IndexWorkflowSessionAsync(string sessionId, CancellationToken ct = default)
    {
        var detail = await sessions.GetDetailAsync(sessionId, ct).ConfigureAwait(false);
        if (detail is null)
        {
            return false;
        }

        var session = detail.Session;
        if (session.StepGroup is not null)
        {
            // Agents of a team work without each other's conclusions (D38), also when a search would find them.
            return false;
        }

        if (!await store.IsIndexingEnabledAsync(session.ProjectId, ct).ConfigureAwait(false))
        {
            return false;
        }

        var sourceKey = "wf:" + session.Id;
        var checkpoint = await store.GetCheckpointAsync(session.ProjectId, sourceKey, ct).ConfigureAwait(false);
        var lastIndexedSeq = checkpoint?.IndexedOffset ?? 0;

        var turns = new List<ConversationTurnInput>();
        long maxSeq = lastIndexedSeq;

        foreach (var msg in detail.Messages)
        {
            if (msg.Status != "complete" || msg.Role is not ("user" or "assistant"))
            {
                continue;
            }

            if (msg.SeqLast <= lastIndexedSeq && msg.Seq <= lastIndexedSeq)
            {
                continue;
            }

            var seq = (int)Math.Min(int.MaxValue, Math.Max(1, msg.Seq));
            var at = msg.CompletedAt ?? msg.CreatedAt;
            turns.Add(new ConversationTurnInput(seq, msg.Role, at, msg.Content));
            if (msg.SeqLast > maxSeq)
            {
                maxSeq = msg.SeqLast;
            }

            if (msg.Seq > maxSeq)
            {
                maxSeq = msg.Seq;
            }
        }

        // Index ONLY concise toolStarted call summaries — NEVER raw toolCompleted stdout!
        foreach (var evt in detail.Events)
        {
            if (evt.Type != "toolStarted" || evt.Seq <= lastIndexedSeq)
            {
                continue;
            }

            var summary = SummarizeStructuredToolEvent(evt.Data);
            if (!string.IsNullOrWhiteSpace(summary))
            {
                var seq = (int)Math.Min(int.MaxValue, Math.Max(1, evt.Seq));
                turns.Add(new ConversationTurnInput(seq, "tool", evt.At, summary));
            }

            if (evt.Seq > maxSeq)
            {
                maxSeq = evt.Seq;
            }
        }

        if (turns.Count == 0 && checkpoint is not null)
        {
            return false;
        }

        turns.Sort((a, b) => (a.Seq ?? 0).CompareTo(b.Seq ?? 0));

        string? ticketKey = null;
        if (!string.IsNullOrWhiteSpace(session.TicketId))
        {
            var ticket = await tickets.GetAsync(session.TicketId, ct).ConfigureAwait(false);
            ticketKey = ticket?.IssueKey;
        }

        var startedAt = session.StartedAt ?? session.CreatedAt;
        var updatedAt = session.EndedAt ?? (turns.Count > 0 ? turns.Max(t => t.At) : startedAt);
        var id = await store.UpsertConversationTurnsAsync(new ConversationUpsertRequest(
            session.ProjectId,
            "workflow",
            sourceKey,
            ProviderWireName(session.Provider),
            session.CliSessionId,
            session.TicketId,
            ticketKey,
            session.WorkflowStep,
            TranscriptPath: null,
            startedAt,
            updatedAt,
            Math.Max(maxSeq, session.LastSeq),
            TranscriptMissing: false,
            ResetExistingTurns: false,
            turns), ct).ConfigureAwait(false);
        return id is not null;
    }

    internal async Task<bool> IndexTerminalAsync(TerminalDescriptor terminal, CancellationToken ct = default)
    {
        if (terminal.Kind != TerminalKind.Agent)
        {
            return false;
        }

        if (!await store.IsIndexingEnabledAsync(terminal.ProjectId, ct).ConfigureAwait(false))
        {
            return false;
        }

        var logPath = LocateTerminalTranscriptPath(terminal);
        var provider = ProviderWireName(terminal.Provider);
        string TranscriptKey(string? id) => string.IsNullOrWhiteSpace(id) ? "term:" + terminal.TerminalId : $"cli:{provider}:{id}";
        var sourceKey = TranscriptKey(terminal.CliSessionId);
        var checkpoint = await store.GetCheckpointAsync(terminal.ProjectId, sourceKey,
            provider, string.IsNullOrWhiteSpace(terminal.CliSessionId) ? logPath : null, ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(logPath))
        {
            if (checkpoint is { TranscriptMissing: false })
            {
                await store.MarkTranscriptMissingAsync(checkpoint.Id, ct).ConfigureAwait(false);
                return true;
            }

            return false;
        }

        var sameFile = string.Equals(checkpoint?.TranscriptPath, logPath, StringComparison.OrdinalIgnoreCase);
        var currentOffset = sameFile ? checkpoint?.IndexedOffset ?? 0 : 0;
        var batch = await logReader.ReadConversationTurnsAsync(terminal.Provider, logPath, currentOffset, ct).ConfigureAwait(false);
        if (batch.FileMissing)
        {
            if (checkpoint is { TranscriptMissing: false })
            {
                await store.MarkTranscriptMissingAsync(checkpoint.Id, ct).ConfigureAwait(false);
                return true;
            }

            return false;
        }

        if (batch.Turns.Count == 0 && !batch.WasReset && batch.NewByteOffset == currentOffset)
        {
            return false;
        }

        var sessionId = terminal.CliSessionId ?? batch.CliSessionId ?? checkpoint?.CliSessionId;
        var turns = batch.Turns
            .Select(t => new ConversationTurnInput(null, t.Role, t.TimestampMs, t.Text))
            .ToList();
        var startedAt = terminal.StartedAt ?? terminal.CreatedAt;
        var updatedAt = Math.Max(terminal.EndedAt ?? startedAt, batch.LastTimestampMs);

        var id = await store.UpsertConversationTurnsAsync(new ConversationUpsertRequest(
            terminal.ProjectId,
            "terminal",
            TranscriptKey(sessionId),
            provider,
            sessionId,
            terminal.TicketId,
            terminal.TicketKey,
            WorkflowStep: null,
            TranscriptPath: logPath,
            startedAt,
            updatedAt,
            batch.NewByteOffset,
            TranscriptMissing: false,
            ResetExistingTurns: batch.WasReset || !sameFile,
            turns,
            ExpectedOffset: checkpoint?.IndexedOffset ?? 0), ct).ConfigureAwait(false);
        return id is not null;
    }

    internal async Task<int> RunBackfillStepAsync(CancellationToken ct = default)
    {
        if (terminals.HasActiveStreamingTerminal())
        {
            return 0;
        }

        var indexed = 0;
        var batchSize = Math.Max(1, options.BackfillBatchSize);

        var recentSessions = await sessions.ListRecentConversationsAsync(batchSize * 4, ct).ConfigureAwait(false);
        foreach (var session in recentSessions)
        {
            if (ct.IsCancellationRequested || terminals.HasActiveStreamingTerminal() || indexed >= batchSize)
            {
                break;
            }

            if (await IndexWorkflowSessionAsync(session.SessionId, ct).ConfigureAwait(false))
            {
                indexed++;
            }
        }

        var allTerminals = terminals.ListAll(includeEnded: true);
        var terminalIndexed = 0;
        foreach (var terminal in allTerminals)
        {
            if (ct.IsCancellationRequested || terminals.HasActiveStreamingTerminal() || terminalIndexed >= batchSize)
            {
                break;
            }

            if (terminal.Kind != TerminalKind.Agent)
            {
                continue;
            }

            if (terminal.Status is TerminalStatus.Exited or TerminalStatus.Stopped or TerminalStatus.Failed or TerminalStatus.Running)
            {
                if (await IndexTerminalAsync(terminal, ct).ConfigureAwait(false))
                {
                    indexed++;
                    terminalIndexed++;
                }
            }
        }

        if (!terminals.HasActiveStreamingTerminal())
        {
            var tracked = await store.ListTrackedTranscriptsAsync(batchSize * 2, ct).ConfigureAwait(false);
            foreach (var (id, path) in tracked)
            {
                if (ct.IsCancellationRequested || terminals.HasActiveStreamingTerminal())
                {
                    break;
                }

                if (!File.Exists(path))
                {
                    await store.MarkTranscriptMissingAsync(id, ct).ConfigureAwait(false);
                }
            }
        }

        return indexed;
    }

    private async Task DrainQueuedAsync(CancellationToken ct)
    {
        var seenSessions = new HashSet<string>(StringComparer.Ordinal);
        while (_pendingSessions.TryDequeue(out var sessionId))
        {
            if (!seenSessions.Add(sessionId))
            {
                continue;
            }

            try
            {
                await IndexWorkflowSessionAsync(sessionId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogDebug(ex, "Failed indexing workflow session {SessionId}.", sessionId);
            }
        }

        var seenTerminals = new HashSet<string>(StringComparer.Ordinal);
        while (_pendingTerminals.TryDequeue(out var descriptor))
        {
            if (!seenTerminals.Add(descriptor.TerminalId))
            {
                continue;
            }

            try
            {
                await IndexTerminalAsync(descriptor, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogDebug(ex, "Failed indexing terminal transcript {TerminalId}.", descriptor.TerminalId);
            }
        }
    }

    private void OnTerminalChanged(TerminalDescriptor descriptor)
    {
        if (descriptor.Kind != TerminalKind.Agent)
        {
            return;
        }

        if (descriptor.Status is TerminalStatus.Exited or TerminalStatus.Stopped or TerminalStatus.Failed)
        {
            _pendingTerminals.Enqueue(descriptor);
            ReleaseSignal();
        }
    }

    private void ReleaseSignal()
    {
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Signal already queued.
        }
        catch (ObjectDisposedException)
        {
            // Stopping.
        }
    }

    private string? LocateTerminalTranscriptPath(TerminalDescriptor terminal)
    {
        if (terminal.Provider == ProviderKind.ClaudeCode)
        {
            return SessionLogLocator.FindClaudeSessionLog(terminal.WorkspacePath, terminal.CliSessionId, options.ClaudeProjectsRoot);
        }

        if (terminal.Provider == ProviderKind.Codex)
        {
            return SessionLogLocator.FindCodexRolloutLog(
                terminal.CodexHomePath,
                terminal.CliSessionId,
                terminal.WorkspacePath,
                terminal.StartedAt ?? terminal.CreatedAt);
        }

        return null;
    }

    private string? SummarizeStructuredToolEvent(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var name = data.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        string? detail = null;
        if (data.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "command", "cmd", "file_path", "path", "pattern", "query", "description" })
            {
                if (input.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.GetString()))
                {
                    detail = prop.GetString()!.Trim();
                    break;
                }
            }
        }

        var raw = string.IsNullOrWhiteSpace(detail) ? $"Using {name}" : $"{name}: {detail}";
        var redacted = redactor.Redact(raw).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (redacted.Length > MaxToolSummaryLength)
        {
            return redacted[..(MaxToolSummaryLength - 1)].TrimEnd() + "\u2026";
        }

        return redacted;
    }

    private static string ProviderWireName(ProviderKind kind) => kind switch
    {
        ProviderKind.ClaudeCode => "claudeCode",
        ProviderKind.Codex => "codex",
        ProviderKind.GeminiCli => "geminiCli",
        _ => "claudeCode",
    };
}
