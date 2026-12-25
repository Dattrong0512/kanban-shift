namespace KanbanShift.Modules.Workflow.Contracts;

public static class ContextKinds
{
    public const string Decision = "decision";
    public const string Interface = "interface";
    public const string Constraint = "constraint";
    public const string Completed = "completed";
    public const string Unresolved = "unresolved";
    public const string Next = "next";
    public const string Evidence = "evidence";
}

/// <summary>One fact that the agents of a ticket share (D40).</summary>
/// <param name="Kind">One of <see cref="ContextKinds"/>.</param>
/// <param name="Author">Who said it, such as Lead or Worker 2.</param>
/// <param name="Stale">It was written for an older version of the ticket, so it has to be checked before anyone builds on it.</param>
public sealed record ContextEntryDto(string Kind, string Topic, int Version, string Content, string? Reason, string Author, int TicketVersion,
    bool Stale, long CreatedAt);

/// <summary>A change of the Lead's provider, model or effort. Status: pending | applied | failed | replaced.</summary>
public sealed record LeadSwitchDto(string Id, AgentChoiceDto From, AgentChoiceDto To, string Status, string? Detail, long CreatedAt, long? SettledAt);

/// <summary>D39: the one Lead of a ticket. It explains, plans, implements, reworks and answers in the chat.</summary>
/// <param name="Selected">What the next turn uses. While a change is pending, a turn that runs still uses the agent it changed from.</param>
/// <param name="Switches">Newest first.</param>
public sealed record LeadDto(AgentChoiceDto Selected, IReadOnlyList<LeadSwitchDto> Switches);
