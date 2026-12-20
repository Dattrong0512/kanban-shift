namespace KanbanShift.Modules.Projects.Contracts;

public sealed record ProjectDto(
    string Id,
    string Name,
    string RepoPath,
    string? CurrentBranch,
    bool InSyncedFolder,
    long CreatedAt,
    long? LastOpenedAt,
    string? DefaultBaseBranch = null);

public sealed record AddProjectResult(ProjectDto? Project, string? Error, string? ErrorCode);

public sealed record UpdateProjectResult(ProjectDto? Project, string? Error, string? ErrorCode);

/// <summary>Public facade of the Projects module (D21).</summary>
public interface IProjectsFacade
{
    Task<IReadOnlyList<ProjectDto>> ListAsync(CancellationToken ct = default);
    Task<ProjectDto?> GetAsync(string id, CancellationToken ct = default);
    Task<AddProjectResult> AddAsync(string path, string? name = null, CancellationToken ct = default);
    Task<UpdateProjectResult> UpdateDefaultBaseBranchAsync(string id, string? defaultBaseBranch, CancellationToken ct = default);
    Task<bool> RemoveAsync(string id, CancellationToken ct = default);
    Task<bool> MarkOpenedAsync(string id, CancellationToken ct = default);
}

/// <summary>D21: modules that own project-scoped indexes or background data clean them up when a project is removed.</summary>
public interface IProjectRemovalHook
{
    Task OnProjectRemovedAsync(string projectId, CancellationToken ct = default);
}

public static class ProjectEvents
{
    public const string Added = "ProjectAdded";
    public const string Removed = "ProjectRemoved";
    public const string Updated = "ProjectUpdated";
}
