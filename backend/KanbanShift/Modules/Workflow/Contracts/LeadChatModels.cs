namespace KanbanShift.Modules.Workflow.Contracts;

/// <summary>D45: the side chat with the Lead of a ticket, and the changes the Lead proposes there.</summary>
/// <param name="Lead">Who answers the next question. Null before the ticket has started.</param>
/// <param name="Workers">The latest attempt of every worker or reviewer of the running or last team run of this revision.</param>
/// <param name="Messages">Oldest first.</param>
/// <param name="Proposals">Oldest first.</param>
public sealed record LeadChatDto(
    string TicketId,
    AgentChoiceDto? Lead,
    Column Column,
    Substate Substate,
    string? Reason,
    int Revision,
    IReadOnlyList<LeadChatWorkerDto> Workers,
    IReadOnlyList<LeadMessageDto> Messages,
    IReadOnlyList<LeadProposalDto> Proposals);

public sealed record LeadChatWorkerDto(string Id, string Role, string Label, string Status, string? Task);

/// <param name="State">One of <see cref="LeadMessageStates"/>.</param>
/// <param name="Problem">Why the question waits or has no answer.</param>
/// <param name="ProposalId">The change that the answer proposes, or null.</param>
/// <param name="Lead">Who answered.</param>
public sealed record LeadMessageDto(
    string Id,
    string Text,
    string State,
    string? Answer,
    string? Problem,
    string? ProposalId,
    AgentChoiceDto? Lead,
    long CreatedAt,
    long? AnsweredAt);

/// <summary>D45: the exact workflow snapshot a proposal was written against.</summary>
public sealed record LeadProposalBasisDto(
    string ProjectId,
    string TicketId,
    int TicketVersion,
    int Revision,
    string Column,
    int? PlanVersion,
    string? PlanHash,
    string? StepRunId);

/// <summary>D45: an append-only audit entry for a proposal.</summary>
public sealed record LeadProposalEventDto(string Id, string Type, string Actor, string? Detail, long At);

/// <summary>D45: a change proposed by the Lead in the side chat. Nothing runs until the user approves it.</summary>
public sealed record LeadProposalDto(
    string Id,
    string MessageId,
    string Kind,
    string Summary,
    string Instructions,
    string Impact,
    string Unchanged,
    string Handling,
    LeadProposalBasisDto Basis,
    string ContentHash,
    string State,
    string? Problem,
    string? DecidedBy,
    long CreatedAt,
    long ExpiresAt,
    long? DecidedAt,
    long? AppliedAt,
    int? AppliedRevision,
    IReadOnlyList<LeadProposalEventDto> Events);

public static class LeadMessageStates
{
    /// <summary>Nobody answers it yet.</summary>
    public const string Waiting = "waiting";

    public const string Answering = "answering";
    public const string Answered = "answered";
    public const string Failed = "failed";

    /// <summary>The app was closed before the answer came. Nothing is sent again without the user.</summary>
    public const string Interrupted = "interrupted";
}

public static class LeadProposalKinds
{
    public const string Code = "code";
    public const string Scope = "scope";
}

public static class LeadProposalStates
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string WaitingSafePoint = "waitingSafePoint";
    public const string Applied = "applied";
    public const string Failed = "failed";
    public const string Rejected = "rejected";
    public const string Expired = "expired";
    public const string Stale = "stale";
}

public static class LeadProposalActors
{
    public const string User = "user";
    public const string Lead = "lead";
    public const string System = "system";
}
