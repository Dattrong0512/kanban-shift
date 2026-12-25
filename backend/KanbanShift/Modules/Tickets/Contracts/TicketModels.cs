namespace KanbanShift.Modules.Tickets.Contracts;

public static class BoardColumns
{
    public const string Backlog = "backlog";
}

public enum ImportOutcome
{
    Imported,
    Updated,
    Unchanged,
    Failed,
}

public sealed record ImportResult(string IssueKey, ImportOutcome Outcome, string? TicketId, int? Version, string? Error, string? ErrorCode);

public sealed record TicketCardDto(
    string Id,
    string IssueKey,
    string Title,
    string? Type,
    string? Priority,
    IReadOnlyList<string> Labels,
    string? JiraStatus,
    string Column,
    string? Substate,
    int Version,
    int AcCount,
    bool AcFound,
    long LastActivityAt)
{
    /// <summary>Opens the ticket in Jira. Null when the stored address is not a safe web address.</summary>
    public string? JiraUrl { get; init; }
}

/// <summary>AC in a version. State: active (unchanged), added (new in this version), modified, removed.</summary>
public sealed record AcDto(string Key, string Text, string State);

public sealed record RequirementDto(string Title, string Description, IReadOnlyList<AcDto> Criteria);

public sealed record TicketVersionDto(int Number, string? ChangeSummary, long CreatedAt);

public sealed record TicketDetailDto(
    string Id,
    string ProjectId,
    string IssueKey,
    string Title,
    string? Type,
    string? Priority,
    IReadOnlyList<string> Labels,
    string? JiraStatus,
    string? JiraUrl,
    string Column,
    string? Substate,
    int Version,
    string Description,
    bool AcFound,
    IReadOnlyList<AcDto> AcceptanceCriteria,
    IReadOnlyList<TicketVersionDto> Versions,
    long? LastRefreshedAt,
    long CreatedAt)
{
    public IReadOnlyList<KanbanShift.Modules.IssueTracking.Contracts.JiraLinkDto> Links { get; init; } = [];

    public int CommentCount { get; init; }

    /// <summary>The Atlassian cloud id of the Jira site this ticket was imported from (D13).</summary>
    public string? JiraCloudId { get; init; }
}

/// <summary>Public facade of the Tickets module (D21).</summary>
public interface ITickets
{
    Task<RequirementDto?> VersionAsync(string ticketId, int number, CancellationToken ct = default);

    Task<IReadOnlyList<ImportResult>> ImportAsync(string projectId, IReadOnlyList<string> issueKeys, CancellationToken ct = default);

    Task<ImportResult?> RefreshAsync(string ticketId, CancellationToken ct = default);

    Task<IReadOnlyList<TicketCardDto>> ListAsync(string projectId, CancellationToken ct = default);

    Task<TicketDetailDto?> GetAsync(string ticketId, CancellationToken ct = default);

    Task<bool> RemoveAsync(string ticketId, CancellationToken ct = default);
}

/// <summary>D21: modules that own active execution or watchers for a ticket retire them when the ticket is removed.</summary>
public interface ITicketRemovalHook
{
    Task OnTicketRemovedAsync(string ticketId, CancellationToken ct = default);
}

public static class TicketEvents
{
    public const string Imported = "TicketImported";
    public const string VersionCreated = "TicketVersionCreated";
    public const string Updated = "TicketUpdated";
    public const string Removed = "TicketRemoved";
}
