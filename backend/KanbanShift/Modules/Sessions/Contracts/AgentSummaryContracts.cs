using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Sessions.Contracts;

/// <summary>Stable camelCase / snake_case status strings emitted by <c>GET /api/projects/{projectId}/agents</c> and <c>AgentSummaryChanged</c>.</summary>
public static class AgentSummaryStatuses
{
    public const string Running = "running";
    public const string Waiting = "waiting";
    public const string NeedsUser = "needs_user";
    public const string PausedTerminal = "paused_terminal";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
    public const string Interrupted = "interrupted";
}

public static class AgentSummaryEventTypes
{
    /// <summary>Rate-limited (at most once every 2s per agent) card summary update sent to the project's SignalR group.</summary>
    public const string Changed = "AgentSummaryChanged";
}

/// <summary>Latest measured token usage reported for an agent session; unavailable fields remain null.</summary>
public sealed record AgentTokenUsageDto(
    long? InputTokens,
    long? OutputTokens,
    long? CacheReadInputTokens,
    long? CacheCreationInputTokens,
    long? TotalTokens,
    long? ContextWindow,
    decimal? ReportedCostUsd = null);

/// <summary>Board-card summary of the active or most recent agent (terminal or structured) on one ticket.</summary>
public sealed record AgentSummaryDto(
    string TicketId,
    string ProjectId,
    string Status,
    ProviderKind? Provider,
    string? Model,
    string? Effort,
    string? LastLine,
    int? ContextPercent,
    bool NeedsUser,
    string? NeedsUserReason,
    long UpdatedAt)
{
    public ProviderKind? CodeProvider { get; init; }

    public string? CodeModel { get; init; }

    public string? CodeEffort { get; init; }

    public ProviderKind? ReviewProvider { get; init; }

    public string? ReviewModel { get; init; }

    public string? ReviewEffort { get; init; }

    /// <summary>Active agent role: <c>code</c> or <c>review</c>.</summary>
    public string? ActiveRole { get; init; }

    /// <summary>True when an editing terminal holds the ticket's workspace writer lease so workflow steps pause.</summary>
    public bool IsTerminalPaused { get; init; }

    /// <summary>Origin of this summary: <c>terminal</c> or <c>session</c>.</summary>
    public string? Source { get; init; }

    public string? SessionId { get; init; }

    public string? TerminalId { get; init; }

    /// <summary>Latest measured token usage when reported by the provider; null when unavailable.</summary>
    public AgentTokenUsageDto? TokenUsage { get; init; }
}

/// <summary>Descriptor of a live or recently ended interactive terminal, matching the Terminals module metadata.</summary>
public sealed record TerminalSessionDescriptor(
    string TerminalId,
    string ProjectId,
    string TicketId,
    string TicketKey,
    ProviderKind Provider,
    string? Model,
    string? Effort,
    string Role,
    bool IsReadOnly,
    string? PermissionMode,
    string? CliSessionId,
    string WorkspacePath,
    string? CodexHomePath,
    string Status,
    string? WaitingCode,
    string? WaitingDetail,
    bool HoldsWorkspaceLease,
    string? ErrorDetail,
    long CreatedAt,
    long? StartedAt,
    long? EndedAt);

/// <summary>Adapter seam allowing the Terminals module (or tests) to feed terminal descriptors into <see cref="IAgentSummaries"/>.</summary>
public interface ITerminalSessionSource
{
    event Action<TerminalSessionDescriptor>? Changed;

    IReadOnlyList<TerminalSessionDescriptor> ListAll(bool includeEnded = true);

    IReadOnlyList<TerminalSessionDescriptor> ListForProject(string projectId, bool includeEnded = true);
}

public sealed class AgentSummaryOptions
{
    /// <summary>Minimum interval between SignalR <c>AgentSummaryChanged</c> emissions per agent (default 2s).</summary>
    public TimeSpan EmitMinInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How often active terminal JSONL logs are polled for appended lines.</summary>
    public TimeSpan TerminalPollInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Optional override for <c>%USERPROFILE%\.claude\projects</c> (used in automated tests).</summary>
    public string? ClaudeProjectsRoot { get; set; }
}

/// <summary>Public facade for board-card agent summaries (<c>GET /api/projects/{projectId}/agents</c>).</summary>
public interface IAgentSummaries
{
    Task<IReadOnlyList<AgentSummaryDto>> ListForProjectAsync(string projectId, CancellationToken ct = default);
}
