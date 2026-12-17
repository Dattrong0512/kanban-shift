namespace KanbanShift.Modules.Memory.Contracts;

public interface IMemory
{
    Task<IReadOnlyList<string>> RecallAsync(string projectId, string query, CancellationToken ct = default);

    Task<int> CountVerifiedAsync(string projectId, CancellationToken ct = default);
}

public sealed record Learning(string Type, string Content, string Evidence, IReadOnlyList<string> Files);

public static class MemoryEvents
{
    public const string Proposed = "LearningProposed";
}
