using KanbanShift.Infrastructure;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Modules.Git;

internal sealed class Workspaces(WorktreeService worktrees, FingerprintService fingerprints, GitDiffService diff, AppPaths paths) : IWorkspaces
{
    public Task<WorkspacePreview> PreviewAsync(string repoPath, string projectId, WorkspaceRequest request, CancellationToken ct = default) =>
        Wrap(() => worktrees.PreviewAsync(repoPath, paths.Worktrees, GitEndpoints.ShortId(projectId), request, ct));

    public Task<WorkspaceResult> CreateAsync(string repoPath, string projectId, WorkspaceRequest request, CancellationToken ct = default) =>
        Wrap(() => worktrees.CreateAsync(repoPath, paths.Worktrees, GitEndpoints.ShortId(projectId), request, ct));

    public Task<Fingerprint> FingerprintAsync(string workspacePath, CancellationToken ct = default) =>
        Wrap(() => fingerprints.ComputeAsync(workspacePath, ct));

    public Task<FileDiff> FileDiffAsync(string workspacePath, string path, CancellationToken ct = default) =>
        Wrap(() => diff.GetFileDiffAsync(workspacePath, DiffMode.Current, null, path, ct));

    private static async Task<T> Wrap<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (GitOperationException ex)
        {
            throw new WorkspaceException(ex.Code, ex.Message, ex.Detail);
        }
    }
}
