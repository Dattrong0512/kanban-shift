using System.Text.Json;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Sessions.Contracts;

/// <summary>One completed structured turn's timestamp and raw usage payload from <c>session_events</c>.</summary>
public sealed record SessionTurnUsageRecord(long At, JsonElement? Usage);

/// <summary>Structured agent session metadata and usage payloads for aggregation by the Usage module (D21).</summary>
public sealed record SessionUsageRecord(
    string SessionId,
    string ProjectId,
    string? TicketId,
    ProviderKind Provider,
    string? Model,
    string? CliSessionId,
    string WorkspacePath,
    SessionStatus Status,
    JsonElement? Usage,
    long CreatedAt,
    long? StartedAt,
    long? EndedAt,
    IReadOnlyList<SessionTurnUsageRecord> Turns)
{
    /// <summary>One of <see cref="AgentRoles"/>; null when the session has none or is older than roles.</summary>
    public string? AgentRole { get; init; }
}

/// <summary>Live structured agent counts: actively running vs waiting (queued or awaiting user approval).</summary>
public sealed record SessionActivityCounts(int Running, int Waiting);

/// <summary>In-memory live usage snapshot of an active structured session before its turn is indexed into Usage.</summary>
public sealed record LiveSessionUsageDto(
    string SessionId,
    ProviderKind Provider,
    string? Model,
    int? ContextPercent,
    AgentTokenUsageDto? TokenUsage);

/// <summary>Read-only usage facade of the Sessions module so Usage never queries <c>agent_sessions</c> directly (D21).</summary>
public interface ISessionUsageQuery
{
    Task<IReadOnlyList<SessionUsageRecord>> ListUsageSinceAsync(long sinceUnixMs, CancellationToken ct = default);

    Task<SessionActivityCounts> GetActivityCountsAsync(CancellationToken ct = default);

    IReadOnlyList<LiveSessionUsageDto> ListLiveUsageForTicket(string ticketId) => [];
}
