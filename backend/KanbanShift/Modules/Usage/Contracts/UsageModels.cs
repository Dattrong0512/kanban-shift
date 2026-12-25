using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Usage.Contracts;

/// <summary>Query parameters accepted by <c>GET /api/usage</c>.</summary>
public sealed record UsageQueryOptions(
    int Days = 30,
    string? Period = null,
    string? ProjectId = null,
    ProviderKind? Provider = null,
    int TzOffsetMinutes = 0);

/// <summary>Top-level payload returned by <c>GET /api/usage</c> (backward-compatible plus the analytics fields).</summary>
public sealed record UsageResponseDto(
    int Days,
    long GeneratedAt,
    UsageSummaryDto Summary,
    IReadOnlyList<DailyUsageDto> Daily,
    IReadOnlyList<TicketUsageDto> ByTicket,
    IReadOnlyList<ProviderQuotaSummaryDto> Quotas,
    UsageOverviewDto? Overview = null,
    IReadOnlyList<UsageHeatmapBucketDto>? Heatmap = null,
    IReadOnlyList<ModelHealthSeriesDto>? ModelHealth = null,
    IReadOnlyList<ModelUsageDto>? ByModel = null,
    IReadOnlyList<ProjectUsageDto>? ByProject = null,
    IReadOnlyList<UsageTurnSummaryDto>? RecentRequests = null,
    IReadOnlyList<UsageTurnSummaryDto>? RecentErrors = null,
    IReadOnlyList<QuotaSnapshotDto>? QuotaSnapshots = null,
    UsageBreakdownDto? Breakdown = null,
    IReadOnlyList<UsageFailureDto>? Failures = null);

/// <summary>Failed turns with the same agent, model and reason. A missing model means that the turn failed before a model ran.</summary>
public sealed record UsageFailureDto(
    ProviderKind Provider,
    string? Model,
    string Reason,
    int Count,
    long LastAtMs);

/// <summary>Headline metrics for the four legacy Usage summary tiles.</summary>
public sealed record UsageSummaryDto(
    long TokensToday,
    int TurnsToday,
    int TicketsToday,
    long Tokens7Days,
    long Previous7DaysTokens,
    double? Tokens7DaysDeltaPercent,
    decimal ReportedCost7DaysUsd,
    int AgentsRunning,
    int AgentsWaiting);

/// <summary>Token and reported-cost totals grouped by day (YYYY-MM-DD), provider, and model.</summary>
public sealed record DailyUsageDto(
    string Day,
    ProviderKind Provider,
    string Model,
    long InputTokens,
    long OutputTokens,
    long TotalTokens,
    int Turns,
    decimal? ReportedCostUsd);

/// <summary>Token and reported-cost totals grouped per ticket, provider, and model within the requested window.</summary>
public sealed record TicketUsageDto(
    string TicketId,
    string TicketKey,
    string TicketTitle,
    ProviderKind Provider,
    string Model,
    int Turns,
    long InputTokens,
    long OutputTokens,
    long TotalTokens,
    decimal? ReportedCostUsd);

/// <summary>Period overview KPIs and sparkline series for the Usage Overview tab.</summary>
public sealed record UsageOverviewDto(
    int RequestCount,
    int SuccessCount,
    int ErrorCount,
    IReadOnlyList<int> RequestSparkline,
    long TotalTokens,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheCreationTokens,
    double? CacheHitPercent,
    IReadOnlyList<long> TokenSparkline,
    decimal? TotalCostUsd,
    decimal ReportedCostUsd,
    decimal EstimatedCostUsd,
    int PricedRequests,
    int TotalRequests,
    IReadOnlyList<decimal> CostSparkline,
    long PeriodStartMs,
    long PeriodEndMs,
    long? PeriodResetsAtMs);

/// <summary>One time-bucket point in the Usage heatmap.</summary>
public sealed record UsageHeatmapBucketDto(
    long BucketStartMs,
    string Label,
    long Tokens,
    int Requests,
    decimal CostUsd);

/// <summary>One status bucket in the per-model health timeline.</summary>
public sealed record ModelHealthBucketDto(
    long BucketStartMs,
    int OkCount,
    int ErrorCount,
    int RateLimitCount);

/// <summary>Health timeline for one provider + model across uniform buckets in the requested window.</summary>
public sealed record ModelHealthSeriesDto(
    ProviderKind Provider,
    string Model,
    double SuccessRate,
    IReadOnlyList<ModelHealthBucketDto> Buckets);

/// <summary>Per-model token, request, and cost share breakdown for distribution charts.</summary>
public sealed record ModelUsageDto(
    ProviderKind Provider,
    string Model,
    int Requests,
    int SuccessCount,
    int ErrorCount,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long TotalTokens,
    double SharePercent,
    decimal? CostUsd,
    double? CostSharePercent);

/// <summary>Per-project request, token, cost, and ticket breakdown.</summary>
public sealed record ProjectUsageDto(
    string ProjectId,
    string ProjectName,
    int Requests,
    long Tokens,
    decimal? CostUsd,
    int TicketCount);

/// <summary>Recent individual turn or error record for the Requests and Errors tabs.</summary>
public sealed record UsageTurnSummaryDto(
    string Id,
    long AtMs,
    ProviderKind Provider,
    string Model,
    string? ProjectId,
    string? TicketId,
    string Status,
    string? ErrorCode,
    long InputTokens,
    long OutputTokens,
    double? CacheHitPercent,
    long TotalTokens,
    decimal? CostUsd,
    long? DurationMs,
    long? TtftMs,
    string? TicketKey = null);

/// <summary>Observed local offline quota snapshot for one provider/profile.</summary>
public sealed record QuotaSnapshotDto(
    ProviderKind Provider,
    string ProfileId,
    string AccountLabel,
    string? Plan,
    long ObservedAtMs,
    IReadOnlyList<QuotaWindowDto> Windows);

/// <summary>One point in the per-session/ticket recent-turns throughput and cache sparkline (up to 14 turns).</summary>
public sealed record RecentTurnStatDto(
    long AtMs,
    long OutputTokens,
    double? SpeedTokPerSec,
    double? CacheHitPercent,
    long? TtftMs);

/// <summary>
/// Per-session or per-ticket compact telemetry statistics returned by <c>/api/sessions/{id}/stats</c> and <c>/api/tickets/{id}/stats</c>.
/// <c>ContextUsedTokens</c> is the latest known context size, <c>ContextStartTokens</c> the size after the first turn that reported one.
/// </summary>
public sealed record SessionStatsDto(
    int Turns,
    int Steps,
    string? ActualModel,
    ProviderKind? Provider,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheCreationTokens,
    long TotalTokens,
    long? ContextUsedTokens,
    long? ContextWindow,
    decimal? ApiEquivalentUsd,
    string CostSource,
    double? AvgSpeedTokPerSec,
    double? PeakSpeedTokPerSec,
    double? LatestSpeedTokPerSec,
    long? LatestOutputTokens,
    long? LatestTtftMs,
    double? CacheHitPercent,
    long? ModelTimeMs,
    long? ToolTimeMs,
    long? FirstTokenLatencyMs,
    IReadOnlyList<RecentTurnStatDto> RecentTurns,
    int SubagentCount,
    long SubagentTokens,
    long CombinedTotalTokens,
    int RequestCount,
    int ToolCallCount,
    double? SubagentCacheHitPercent,
    decimal? SubagentEstCostUsd,
    decimal? CombinedEstCostUsd,
    string StreamMode,
    ContextBreakdown? ContextBreakdown = null,
    long? ContextStartTokens = null);

/// <summary>Tokens of the latest request: new input (cache writes included), input read from the cache, and output.</summary>
public sealed record ContextBreakdown(long Input, long Cached, long Output);

/// <summary>Terminal session metadata consumed by Usage to locate CLI JSONL logs and deduplicate resumed sessions.</summary>
public sealed record UsageTerminalDescriptor(
    string TerminalId,
    string ProjectId,
    string TicketId,
    string TicketKey,
    ProviderKind Provider,
    string? Model,
    string? CliSessionId,
    string? ResumedFromSessionId,
    string WorkspacePath,
    string? CodexHomePath,
    string Status,
    long CreatedAt,
    long? StartedAt,
    long? EndedAt);

/// <summary>Adapter seam allowing Usage to read terminal descriptors and live counts without cross-module coupling (D21).</summary>
public interface ITerminalUsageSource
{
    IReadOnlyList<UsageTerminalDescriptor> ListTerminals();

    (int Running, int Waiting) GetLiveCounts();
}

/// <summary>Configuration and test isolation overrides for terminal session log discovery (D5: never reads credentials).</summary>
public sealed class UsageOptions
{
    public string? ClaudeProjectsDirectoryOverride { get; init; }

    public string? CodexSessionsDirectoryOverride { get; init; }

    public bool ScanWorkspaceLogs { get; init; } = true;
}

/// <summary>Per-session token, context and cost totals for one ticket, keyed by <c>sessionId</c>. One indexed query, no N+1.</summary>
public sealed record SessionUsageSummaryDto(
    string SessionId,
    string? ActualModel,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheCreationTokens,
    long TotalTokens,
    long? ContextUsedTokens,
    long? ContextWindow,
    int? ContextPercent,
    decimal? EstimatedCostUsd,
    int Turns);

/// <summary>Public facade of the Usage module (D21).</summary>
public interface IUsageService
{
    Task<UsageResponseDto> GetUsageAsync(UsageQueryOptions query, CancellationToken ct = default);

    /// <summary>The turns of the same query as CSV text.</summary>
    Task<string> ExportCsvAsync(UsageQueryOptions query, CancellationToken ct = default);

    Task<SessionStatsDto?> GetSessionStatsAsync(string sessionId, CancellationToken ct = default);

    Task<SessionStatsDto?> GetTicketStatsAsync(string ticketId, CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, SessionUsageSummaryDto>> ListTicketSessionUsageAsync(string ticketId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, SessionUsageSummaryDto>>(new Dictionary<string, SessionUsageSummaryDto>(StringComparer.Ordinal));
}
