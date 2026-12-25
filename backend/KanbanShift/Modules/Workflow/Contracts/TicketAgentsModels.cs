using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Workflow.Contracts;

/// <summary>One agent session of a ticket's current revision, for the ticket Agents panel.</summary>
public sealed record TicketAgentRowDto(
    string Id,
    string? StepRunId,
    Column? Step,
    string Role,
    int Position,
    string Label,
    string? TaskTitle,
    string? TaskInstructions,
    IReadOnlyList<string> Paths,
    ProviderKind Provider,
    string? Model,
    string? Effort,
    string Status,
    int Attempt,
    long StartedAt,
    long? EndedAt,
    long? ContextTokens,
    long? ContextWindow,
    int? ContextPercent,
    long InputTokens,
    long OutputTokens,
    long CachedTokens,
    long TotalTokens,
    decimal? EstimatedCostUsd,
    string? SessionId,
    string? Summary,
    IReadOnlyList<string> ChangedFiles,
    string? Detail);

/// <summary>Usage totals across a set of agent sessions. <see cref="EstimatedCostUsd"/> is null when no session has a known price.</summary>
public sealed record TicketAgentsTotalsDto(
    int Sessions,
    long InputTokens,
    long OutputTokens,
    long CachedTokens,
    long TotalTokens,
    decimal? EstimatedCostUsd);

/// <summary>Workers used out of the configured limit for the active or latest team step.</summary>
public sealed record TicketWorkersCountDto(int Used, int Limit);

/// <summary>A Lead switch with the usage before and after it where it can be told from the sessions.</summary>
public sealed record TicketLeadSwitchDto(
    string Id,
    AgentChoiceDto From,
    AgentChoiceDto To,
    string Status,
    string? Detail,
    long CreatedAt,
    long? SettledAt,
    TicketAgentsTotalsDto? UsageBefore,
    TicketAgentsTotalsDto? UsageAfter);

/// <summary>
/// Response of <c>GET /api/tickets/{ticketId}/agents</c>: every agent session of the ticket's current revision,
/// newest step first, with totals, worker counts and Lead model history.
/// </summary>
public sealed record TicketAgentsDto(
    string TicketId,
    int Revision,
    Column Column,
    string? Phase,
    TicketWorkersCountDto Workers,
    IReadOnlyList<TicketAgentRowDto> Agents,
    TicketAgentsTotalsDto Totals,
    IReadOnlyList<TicketLeadSwitchDto> Switches);
