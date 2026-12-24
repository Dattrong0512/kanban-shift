namespace KanbanShift.Modules.Usage.Contracts;

/// <summary>
/// A share of the period totals. <paramref name="CostUsd"/> is null when no request has a price, and is not rounded, so the parts add up.
/// <paramref name="TimeMs"/> is the agents' own time without subagents, which run at the same time; null when no request was timed.
/// </summary>
public sealed record UsageAmountDto(int Requests, long Tokens, decimal? CostUsd, long? TimeMs);

/// <summary>Usage of one workflow step. A null <paramref name="Step"/> holds chat, terminals and everything else without a step.</summary>
public sealed record StepUsageDto(string? Step, UsageAmountDto Amount);

/// <summary>
/// How much went into repeating steps. A request counts only for the step run it belongs to by session and time; every other request is
/// <paramref name="Unattributed"/>. The three parts add up to the total.
/// </summary>
public sealed record ReworkUsageDto(UsageAmountDto FirstRuns, UsageAmountDto Rework, UsageAmountDto Unattributed);

/// <summary>One ticket with its steps. A null <paramref name="TicketId"/> holds the usage without a ticket.</summary>
public sealed record TicketStepUsageDto(
    string? TicketId,
    string? TicketKey,
    string? TicketTitle,
    UsageAmountDto Total,
    IReadOnlyList<StepUsageDto> Steps,
    ReworkUsageDto Rework);

/// <summary>The period totals of <see cref="UsageOverviewDto"/>, split by step and by ticket.</summary>
public sealed record UsageBreakdownDto(IReadOnlyList<StepUsageDto> Steps, ReworkUsageDto Rework, IReadOnlyList<TicketStepUsageDto> Tickets);
