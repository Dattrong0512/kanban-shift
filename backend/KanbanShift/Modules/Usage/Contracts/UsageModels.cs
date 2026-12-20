using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Usage.Contracts;

/// <summary>Top-level payload returned by <c>GET /api/usage?days=30</c>.</summary>
public sealed record UsageResponseDto(
    int Days,
    long GeneratedAt,
    UsageSummaryDto Summary,
    IReadOnlyList<DailyUsageDto> Daily,
    IReadOnlyList<TicketUsageDto> ByTicket,
    IReadOnlyList<ProviderQuotaSummaryDto> Quotas);

/// <summary>Headline metrics for the four Usage summary tiles.</summary>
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

/// <summary>Token and reported-cost totals grouped by UTC day (YYYY-MM-DD), provider, and model.</summary>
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

/// <summary>Public facade of the Usage module (D21).</summary>
public interface IUsageService
{
    Task<UsageResponseDto> GetUsageAsync(int days = 30, string? projectId = null, CancellationToken ct = default);
}
