namespace KanbanShift.Modules.Memory.Contracts;

public sealed record ConversationSnippet(
    string ConversationId,
    string? TicketKey,
    string Provider,
    string? WorkflowStep,
    string Role,
    long At,
    string Snippet);

public interface IMemory
{
    Task<IReadOnlyList<string>> RecallAsync(string projectId, string query, CancellationToken ct = default);

    Task<IReadOnlyList<string>> RecallAsync(string projectId, string query, string? ticketId, CancellationToken ct = default) =>
        RecallAsync(projectId, query, ct);

    Task<int> CountVerifiedAsync(string projectId, CancellationToken ct = default);

    Task<IReadOnlyList<ConversationSnippet>> SearchConversationsAsync(
        string projectId,
        string query,
        string? ticketKey = null,
        int limit = 5,
        CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ConversationSnippet>>([]);
}

public sealed record Learning(string Type, string Content, string Evidence, IReadOnlyList<string> Files);

public static class MemoryEvents
{
    public const string Proposed = "LearningProposed";
}
