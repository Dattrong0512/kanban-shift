using System.Text.Json;
using System.Text.Json.Nodes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Sessions.SessionLogs;

namespace KanbanShift.Modules.Sessions.AgentSummaries;

/// <summary>
/// Live structured-session summary state updated directly by <see cref="SessionManager"/>.
/// Kept dependency-free of Workflow/Terminals so DI remains strictly acyclic (D21).
/// </summary>
internal sealed class StructuredSessionTracker(SecretRedactor redactor, TimeProvider time)
{
    private readonly Dictionary<string, List<StructuredSummaryState>> _byTicket = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private long _order;

    internal event Action<StructuredSummarySnapshot>? Updated;

    internal sealed record StructuredSummarySnapshot(
        string SessionId,
        string ProjectId,
        string TicketId,
        ProviderKind Provider,
        string? Model,
        string? Effort,
        string ActiveRole,
        SessionStatus Status,
        string? StatusCode,
        string? LastLine,
        int? ContextPercent,
        bool NeedsUser,
        string? NeedsUserReason,
        long UpdatedAt,
        AgentTokenUsageDto? TokenUsage = null);

    private sealed class StructuredSummaryState
    {
        public required string SessionId { get; set; }
        public required string ProjectId { get; set; }
        public required string TicketId { get; set; }
        public ProviderKind Provider { get; set; }
        public string? Model { get; set; }
        public string? Effort { get; set; }
        public string ActiveRole { get; set; } = "code";
        public SessionStatus Status { get; set; }
        public string? StatusCode { get; set; }
        public string? LastLine { get; set; }
        public int? ContextPercent { get; set; }
        public AgentTokenUsageDto? TokenUsage { get; set; }
        public bool NeedsUser { get; set; }
        public string? NeedsUserReason { get; set; }
        public long UpdatedAt { get; set; }

        /// <summary>Several updates can have the same time.</summary>
        public long Order { get; set; }
    }

    internal IReadOnlyList<StructuredSummarySnapshot> SnapshotForProject(string projectId)
    {
        lock (_gate)
        {
            return [.. _byTicket.Values.Select(Foremost)
                .Where(s => string.Equals(s.ProjectId, projectId, StringComparison.Ordinal))
                .Select(ToSnapshot)];
        }
    }

    internal StructuredSummarySnapshot? SnapshotForTicket(string ticketId)
    {
        lock (_gate)
        {
            return _byTicket.TryGetValue(ticketId, out var states) ? ToSnapshot(Foremost(states)) : null;
        }
    }

    internal IReadOnlyList<LiveSessionUsageDto> SnapshotAllForTicket(string ticketId)
    {
        lock (_gate)
        {
            if (!_byTicket.TryGetValue(ticketId, out var states) || states.Count == 0)
            {
                return [];
            }

            return
            [
                .. states.Select(s => new LiveSessionUsageDto(s.SessionId, s.Provider, s.Model, s.ContextPercent, s.TokenUsage)),
            ];
        }
    }

    internal void OnStatusChanged(
        string sessionId,
        string projectId,
        string? ticketId,
        ProviderKind provider,
        string? model,
        string? effort,
        AgentMode mode,
        string? workflowStep,
        SessionStatus status,
        string? statusCode,
        string? statusDetail)
    {
        if (string.IsNullOrWhiteSpace(ticketId))
        {
            return;
        }

        StructuredSummarySnapshot snapshot;
        lock (_gate)
        {
            var state = GetOrUpdateLocked(sessionId, projectId, ticketId, provider, model, effort, mode, workflowStep);
            state.Status = status;
            state.StatusCode = statusCode;
            state.UpdatedAt = Now();

            if (status == SessionStatus.AwaitingApproval)
            {
                state.NeedsUser = true;
                state.NeedsUserReason ??= "Approval needed";
            }
            else if (status is SessionStatus.Running or SessionStatus.Completed or SessionStatus.Cancelled or SessionStatus.Interrupted or SessionStatus.Failed)
            {
                state.NeedsUser = false;
                state.NeedsUserReason = null;
            }

            if (status is SessionStatus.Failed or SessionStatus.Interrupted && !string.IsNullOrWhiteSpace(statusDetail))
            {
                if (AgentLineFormatter.Format(statusDetail, redactor) is { } detailLine)
                {
                    state.LastLine = detailLine;
                }
            }

            snapshot = Update(state);
        }

        Updated?.Invoke(snapshot);
    }

    internal void OnStarted(string sessionId, string projectId, string? ticketId, ProviderKind provider, string? model, string? effort,
        AgentMode mode, string? workflowStep)
    {
        if (string.IsNullOrWhiteSpace(ticketId))
        {
            return;
        }

        StructuredSummarySnapshot snapshot;
        lock (_gate)
        {
            var state = GetOrUpdateLocked(sessionId, projectId, ticketId, provider, model, effort, mode, workflowStep);
            if (!string.IsNullOrWhiteSpace(model))
            {
                state.Model = model;
            }

            state.UpdatedAt = Now();
            snapshot = Update(state);
        }

        Updated?.Invoke(snapshot);
    }

    internal void OnMessageText(string sessionId, string projectId, string? ticketId, ProviderKind provider, string? model, string? effort,
        AgentMode mode, string? workflowStep, string? accumulatedText)
    {
        if (string.IsNullOrWhiteSpace(ticketId))
        {
            return;
        }

        var line = AgentLineFormatter.ExtractLastMeaningfulLine(accumulatedText, redactor);
        if (line is null)
        {
            return;
        }

        StructuredSummarySnapshot snapshot;
        lock (_gate)
        {
            var state = GetOrUpdateLocked(sessionId, projectId, ticketId, provider, model, effort, mode, workflowStep);
            state.LastLine = line;
            state.UpdatedAt = Now();
            snapshot = Update(state);
        }

        Updated?.Invoke(snapshot);
    }

    internal void OnToolStarted(string sessionId, string projectId, string? ticketId, ProviderKind provider, string? model, string? effort,
        AgentMode mode, string? workflowStep, string? toolName, JsonNode? input)
    {
        if (string.IsNullOrWhiteSpace(ticketId))
        {
            return;
        }

        var line = FormatToolLine(toolName, input, isApproval: false, description: null, redactor);
        if (line is null)
        {
            return;
        }

        StructuredSummarySnapshot snapshot;
        lock (_gate)
        {
            var state = GetOrUpdateLocked(sessionId, projectId, ticketId, provider, model, effort, mode, workflowStep);
            state.LastLine = line;
            state.UpdatedAt = Now();
            snapshot = Update(state);
        }

        Updated?.Invoke(snapshot);
    }

    internal void OnToolCompleted(string sessionId, string projectId, string? ticketId, ProviderKind provider, string? model, string? effort,
        AgentMode mode, string? workflowStep, string? output, bool isError)
    {
        if (string.IsNullOrWhiteSpace(ticketId) || !isError)
        {
            return;
        }

        var line = AgentLineFormatter.ExtractLastMeaningfulLine(output, redactor);
        if (line is null)
        {
            return;
        }

        StructuredSummarySnapshot snapshot;
        lock (_gate)
        {
            var state = GetOrUpdateLocked(sessionId, projectId, ticketId, provider, model, effort, mode, workflowStep);
            state.LastLine = line;
            state.UpdatedAt = Now();
            snapshot = Update(state);
        }

        Updated?.Invoke(snapshot);
    }

    internal void OnApprovalRequested(string sessionId, string projectId, string? ticketId, ProviderKind provider, string? model, string? effort,
        AgentMode mode, string? workflowStep, string? toolName, JsonNode? input, string? description)
    {
        if (string.IsNullOrWhiteSpace(ticketId))
        {
            return;
        }

        var line = FormatToolLine(toolName, input, isApproval: true, description, redactor) ?? "Approval needed";
        StructuredSummarySnapshot snapshot;
        lock (_gate)
        {
            var state = GetOrUpdateLocked(sessionId, projectId, ticketId, provider, model, effort, mode, workflowStep);
            state.Status = SessionStatus.AwaitingApproval;
            state.NeedsUser = true;
            state.NeedsUserReason = "Approval needed";
            state.LastLine = line;
            state.UpdatedAt = Now();
            snapshot = Update(state);
        }

        Updated?.Invoke(snapshot);
    }

    internal void OnApprovalResolved(string sessionId, string projectId, string? ticketId, ProviderKind provider, string? model, string? effort,
        AgentMode mode, string? workflowStep, bool allowed)
    {
        if (string.IsNullOrWhiteSpace(ticketId))
        {
            return;
        }

        StructuredSummarySnapshot snapshot;
        lock (_gate)
        {
            var state = GetOrUpdateLocked(sessionId, projectId, ticketId, provider, model, effort, mode, workflowStep);
            state.NeedsUser = false;
            state.NeedsUserReason = null;
            state.Status = SessionStatus.Running;
            if (!allowed)
            {
                state.LastLine = "Approval denied";
            }

            state.UpdatedAt = Now();
            snapshot = Update(state);
        }

        Updated?.Invoke(snapshot);
    }

    internal void OnUsage(string sessionId, string projectId, string? ticketId, ProviderKind provider, string? model, string? effort,
        AgentMode mode, string? workflowStep, JsonNode? usage)
    {
        if (string.IsNullOrWhiteSpace(ticketId) || usage is null)
        {
            return;
        }

        StructuredSummarySnapshot? snapshot = null;
        lock (_gate)
        {
            var state = GetOrUpdateLocked(sessionId, projectId, ticketId, provider, model, effort, mode, workflowStep);
            var effectiveModel = model ?? state.Model;
            var pct = StructuredUsageCalculator.ComputeContextPercent(provider, effectiveModel, usage);
            var tokenUsage = StructuredUsageCalculator.ParseTokenUsage(provider, effectiveModel, usage);
            var changed = false;

            if (pct is not null && pct != state.ContextPercent)
            {
                state.ContextPercent = pct;
                changed = true;
            }

            if (tokenUsage is not null && tokenUsage != state.TokenUsage)
            {
                state.TokenUsage = tokenUsage;
                changed = true;
            }

            if (changed)
            {
                state.UpdatedAt = Now();
                snapshot = Update(state);
            }
        }

        if (snapshot is not null)
        {
            Updated?.Invoke(snapshot);
        }
    }

    internal static string RoleFor(AgentMode mode, string? workflowStep)
    {
        if (mode == AgentMode.Review
            || string.Equals(workflowStep, "codeReview", StringComparison.OrdinalIgnoreCase))
        {
            return "review";
        }

        return "code";
    }

    internal static string? FormatToolLine(string? toolName, JsonNode? input, bool isApproval, string? description, SecretRedactor redactor)
    {
        var name = toolName ?? "tool";
        var obj = input as JsonObject;
        if (name.Equals("Bash", StringComparison.OrdinalIgnoreCase)
            || name.Equals("PowerShell", StringComparison.OrdinalIgnoreCase)
            || name.Equals("commandExecution", StringComparison.OrdinalIgnoreCase))
        {
            var cmd = ExtractCommand(obj);
            if (!string.IsNullOrWhiteSpace(cmd))
            {
                return AgentLineFormatter.Format(isApproval ? $"Wants to run: {cmd}" : $"Running: {cmd}", redactor);
            }

            return AgentLineFormatter.Format(isApproval ? $"Wants to run {name}" : $"Running {name}\u2026", redactor);
        }

        if (name.Equals("Edit", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Write", StringComparison.OrdinalIgnoreCase)
            || name.Equals("MultiEdit", StringComparison.OrdinalIgnoreCase)
            || name.Equals("fileChange", StringComparison.OrdinalIgnoreCase))
        {
            var target = ExtractFilePath(obj);
            if (!string.IsNullOrWhiteSpace(target))
            {
                var shortPath = AgentLineFormatter.ShortPath(target);
                return AgentLineFormatter.Format(isApproval ? $"Wants to edit {shortPath}" : $"Editing {shortPath}", redactor);
            }

            return AgentLineFormatter.Format(isApproval ? "Wants to edit files" : "Editing files", redactor);
        }

        if (name.Equals("Read", StringComparison.OrdinalIgnoreCase) || name.Equals("View", StringComparison.OrdinalIgnoreCase))
        {
            var target = ExtractFilePath(obj);
            return AgentLineFormatter.Format(target is null ? "Reading workspace" : $"Reading {AgentLineFormatter.ShortPath(target)}", redactor);
        }

        if (name.Equals("Grep", StringComparison.OrdinalIgnoreCase) || name.Equals("Glob", StringComparison.OrdinalIgnoreCase))
        {
            var pattern = Str(obj?["pattern"]) ?? Str(obj?["query"]);
            return AgentLineFormatter.Format(pattern is null ? $"Searching ({name})" : $"Searching {pattern}", redactor);
        }

        if (!string.IsNullOrWhiteSpace(description))
        {
            return AgentLineFormatter.Format(description, redactor);
        }

        return AgentLineFormatter.Format(isApproval ? $"Wants to use {name}" : $"Using {name}", redactor);
    }

    private StructuredSummaryState GetOrUpdateLocked(
        string sessionId,
        string projectId,
        string ticketId,
        ProviderKind provider,
        string? model,
        string? effort,
        AgentMode mode,
        string? workflowStep)
    {
        var role = RoleFor(mode, workflowStep);
        if (!_byTicket.TryGetValue(ticketId, out var states))
        {
            _byTicket[ticketId] = states = [];
        }

        var state = states.Find(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));
        if (state is null)
        {
            // A ticket has one session at a time, or several agents of a team (D38). What ended before is not news any more.
            states.RemoveAll(s => Rank(s) == Ended);
            state = new StructuredSummaryState
            {
                SessionId = sessionId,
                ProjectId = projectId,
                TicketId = ticketId,
                Provider = provider,
                Model = model,
                Effort = effort,
                ActiveRole = role,
                Status = SessionStatus.Queued,
                UpdatedAt = Now(),
            };
            states.Add(state);
            return state;
        }

        state.Provider = provider;
        if (!string.IsNullOrWhiteSpace(model))
        {
            state.Model = model;
        }

        if (!string.IsNullOrWhiteSpace(effort))
        {
            state.Effort = effort;
        }

        state.ActiveRole = role;
        return state;
    }

    private const int Ended = 4;

    /// <summary>The board shows one agent of a ticket: the one that needs the user, else one that works.</summary>
    private static int Rank(StructuredSummaryState s) => s switch
    {
        { NeedsUser: true } or { Status: SessionStatus.AwaitingApproval } => 0,
        { Status: SessionStatus.Running or SessionStatus.Starting } => 1,
        { Status: SessionStatus.Queued } => 2,
        { Status: SessionStatus.Idle } => 3,
        _ => Ended,
    };

    private static StructuredSummaryState Foremost(List<StructuredSummaryState> states) => states.OrderBy(Rank).ThenByDescending(s => s.Order).First();

    private StructuredSummarySnapshot Update(StructuredSummaryState state)
    {
        state.Order = ++_order;
        return ToSnapshot(Foremost(_byTicket[state.TicketId]));
    }

    private static StructuredSummarySnapshot ToSnapshot(StructuredSummaryState s) =>
        new(s.SessionId, s.ProjectId, s.TicketId, s.Provider, s.Model, s.Effort, s.ActiveRole, s.Status, s.StatusCode, s.LastLine,
            s.ContextPercent, s.NeedsUser, s.NeedsUserReason, s.UpdatedAt, s.TokenUsage);

    private long Now() => time.GetUtcNow().ToUnixTimeMilliseconds();

    private static string? ExtractCommand(JsonObject? obj)
    {
        if (obj is null)
        {
            return null;
        }

        var cmd = obj["command"] ?? obj["cmd"];
        if (cmd is JsonValue v && v.TryGetValue<string>(out var s))
        {
            return s;
        }

        if (cmd is JsonArray arr)
        {
            var parts = arr.OfType<JsonValue>()
                .Select(x => x.TryGetValue<string>(out var p) ? p : null)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToList();
            return parts.Count > 0 ? string.Join(' ', parts) : null;
        }

        return null;
    }

    private static string? ExtractFilePath(JsonObject? obj)
    {
        if (obj is null)
        {
            return null;
        }

        var direct = Str(obj["file_path"]) ?? Str(obj["path"]) ?? Str(obj["notebook_path"]);
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        if (obj["changes"] is JsonArray arr)
        {
            foreach (var item in arr.OfType<JsonObject>())
            {
                var p = Str(item["path"]);
                if (!string.IsNullOrWhiteSpace(p))
                {
                    return p;
                }
            }
        }
        else if (obj["changes"] is JsonObject map)
        {
            foreach (var kv in map)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                {
                    return kv.Key;
                }
            }
        }

        return null;
    }

    private static string? Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
