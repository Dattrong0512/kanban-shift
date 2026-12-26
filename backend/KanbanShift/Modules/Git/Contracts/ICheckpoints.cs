using System.Text.Json.Serialization;

namespace KanbanShift.Modules.Git.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<CheckpointReason>))]
public enum CheckpointReason
{
    [JsonStringEnumMemberName("turn")]
    Turn,

    [JsonStringEnumMemberName("takeover")]
    Takeover,

    [JsonStringEnumMemberName("restore")]
    Restore,

    [JsonStringEnumMemberName("manual")]
    Manual,
}

public sealed record CheckpointDto(
    string Id,
    long CreatedAt,
    CheckpointReason Reason,
    string? Label,
    int Files,
    long Additions,
    long Deletions);

/// <summary>What changed in the workspace since a checkpoint.</summary>
public interface ICheckpointChanges
{
    Task<WorkspaceChangesDto> ChangesAsync(string ticketId, string id, CancellationToken ct = default);
}

public interface ICheckpoints
{
    Task<CheckpointDto> SaveAsync(
        string ticketId, string workspacePath, CheckpointReason reason, string? label, CancellationToken ct = default);

    Task<IReadOnlyList<CheckpointDto>> ListAsync(string ticketId, CancellationToken ct = default);

    Task<CheckpointDto> RestoreAsync(string ticketId, string checkpointId, CancellationToken ct = default);

    Task DeleteForTicketAsync(string ticketId, CancellationToken ct = default);
}
