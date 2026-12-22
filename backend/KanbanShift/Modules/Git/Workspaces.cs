using KanbanShift.Infrastructure;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Modules.Git;

internal sealed class Workspaces(
    WorktreeService worktrees,
    FingerprintService fingerprints,
    GitDiffService diff,
    GitService git,
    RepoWatcher watcher,
    AppPaths paths) : IWorkspaces
{
    public Task<WorkspacePreview> PreviewAsync(string repoPath, string projectId, WorkspaceRequest request, CancellationToken ct = default) =>
        Wrap(() => worktrees.PreviewAsync(repoPath, paths.Worktrees, GitEndpoints.ShortId(projectId), request, ct));

    public Task<WorkspaceResult> CreateAsync(string repoPath, string projectId, WorkspaceRequest request, CancellationToken ct = default) =>
        Wrap(() => worktrees.CreateAsync(repoPath, paths.Worktrees, GitEndpoints.ShortId(projectId), request, ct));

    public Task<Fingerprint> FingerprintAsync(string workspacePath, CancellationToken ct = default) =>
        Wrap(() => fingerprints.ComputeAsync(workspacePath, ct));

    public Task<FileDiff> FileDiffAsync(string workspacePath, string path, DiffMode mode, string? baseRef, CancellationToken ct = default) =>
        Wrap(() => diff.GetFileDiffAsync(workspacePath, mode, baseRef, path, force: false, ct));

    public Task<FileDiff> FileDiffAsync(string workspacePath, string path, DiffMode mode, string? baseRef, bool force, CancellationToken ct = default) =>
        Wrap(() => diff.GetFileDiffAsync(workspacePath, mode, baseRef, path, force, ct));

    public Task<string?> CurrentBranchAsync(string workspacePath, CancellationToken ct = default) =>
        Wrap(() => git.GetCurrentBranchAsync(workspacePath, ct));

    public IDisposable WatchWorkspace(string projectId, string workspaceId, string path) =>
        watcher.WatchWorkspace(projectId, workspaceId, path);

    public void UnwatchWorkspace(string projectId, string workspaceId) =>
        watcher.UnwatchWorkspace(projectId, workspaceId);

    public Task<string> CompareTreesAsync(string workspacePath, string before, string after, CancellationToken ct = default) =>
        Wrap(() => GitRunner.RunCheckedAsync(workspacePath, ["diff", "--no-ext-diff", "--no-textconv", before, after, "--"],
            "diff_failed", readOnly: true, ct: ct));

    public Task<DiffSummary> DiffSummaryAsync(string workspacePath, DiffMode mode, string? baseRef, CancellationToken ct = default) =>
        Wrap(() => diff.GetSummaryAsync(workspacePath, mode, baseRef, ct));

    public Task<WorkspaceChangesDto> ChangesAsync(
        string workspacePath,
        DiffMode mode,
        string? baseRef,
        bool includeContent = true,
        IReadOnlyList<string>? paths = null,
        bool force = false,
        CancellationToken ct = default) =>
        Wrap(() => diff.GetChangesAsync(workspacePath, mode, baseRef, includeContent, paths, force, ct));

    public Task<WorkingTreeStatus> StatusAsync(string workspacePath, CancellationToken ct = default) =>
        Wrap(() => git.GetStatusAsync(workspacePath, ct));

    public Task<BranchList> BranchesAsync(string workspacePath, CancellationToken ct = default) =>
        Wrap(() => git.GetBranchesAsync(workspacePath, ct));

    public Task<BranchList> BranchesAsync(string workspacePath, string? preferredBase, CancellationToken ct = default) =>
        Wrap(() => git.GetBranchesAsync(workspacePath, preferredBase, ct));

    public Task<string> DetectDefaultBaseAsync(string workspacePath, string? preferredBase = null, CancellationToken ct = default) =>
        Wrap(() => GitDiffService.DetectDefaultBaseAsync(workspacePath, preferredBase, ct));

    public Task<WorkingTreeStatus> StageAsync(string workspacePath, IReadOnlyList<string> paths, CancellationToken ct = default) =>
        Wrap(() => git.StageAsync(workspacePath, paths, ct));

    public Task<WorkingTreeStatus> UnstageAsync(string workspacePath, IReadOnlyList<string> paths, CancellationToken ct = default) =>
        Wrap(() => git.UnstageAsync(workspacePath, paths, ct));

    public Task<PublishPreview> PublishPreviewAsync(string workspacePath, CancellationToken ct = default) =>
        Wrap(() => git.PreviewPublishAsync(workspacePath, null, ct));

    public Task<CommitResult> CommitAsync(string workspacePath, string message, IReadOnlyList<string> paths, CancellationToken ct = default) =>
        Wrap(() => git.CommitAsync(workspacePath, message, paths, ct));

    public Task<CommitResult> CommitStagedAsync(string workspacePath, string message, CancellationToken ct = default) =>
        Wrap(() => git.CommitStagedAsync(workspacePath, message, ct));

    public Task<CommitMessageSuggestion> GenerateCommitMessageAsync(string workspacePath, string? ticketKey = null, string? ticketTitle = null,
        string? planSummary = null, CancellationToken ct = default) =>
        Wrap(() => git.GenerateCommitMessageAsync(workspacePath, ticketKey, ticketTitle, planSummary, ct));

    public Task<PushResult> PushAsync(string workspacePath, bool acknowledgeSecrets, string? previewToken = null, CancellationToken ct = default) =>
        Wrap(() => git.PushAsync(workspacePath, null, acknowledgeSecrets, previewToken, ct));

    public Task<MergePreview> PreviewMergeAsync(string repoPath, string sourceBranch, CancellationToken ct = default) =>
        Wrap(() => git.PreviewMergeAsync(repoPath, sourceBranch, ct));

    public Task<MergeResult> MergeAsync(string repoPath, string sourceBranch, CancellationToken ct = default) =>
        Wrap(() => git.MergeAsync(repoPath, sourceBranch, ct));

    public Task<CleanupResult> CleanupWorkspaceAsync(
        string repoPath,
        string? worktreePath,
        string? branchName,
        bool deleteBranch = true,
        CancellationToken ct = default) =>
        Wrap(() => worktrees.CleanupAsync(repoPath, worktreePath, branchName, deleteBranch, ct));

    public Task DeleteBranchAsync(string repoPath, string branchName, CancellationToken ct = default) =>
        Wrap(() => git.DeleteBranchAsync(repoPath, branchName, ct));

    public Task<SyncResult> SyncFromBaseAsync(
        string workspacePath,
        string? baseBranch = null,
        string? strategy = null,
        bool fetchFirst = false,
        CancellationToken ct = default) =>
        Wrap(() => git.SyncFromBaseAsync(workspacePath, baseBranch, strategy, fetchFirst, ct));

    public Task<IReadOnlyList<CommitInfo>> ListCommitsAsync(
        string workspacePath,
        int limit = 15,
        string? baseRef = null,
        CancellationToken ct = default) =>
        Wrap(() => git.ListCommitsAsync(workspacePath, limit, baseRef, ct));

    public Task<RevertResult> RevertCommitAsync(string workspacePath, string sha, CancellationToken ct = default) =>
        Wrap(() => git.RevertCommitAsync(workspacePath, sha, ct));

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

    private static async Task Wrap(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (GitOperationException ex)
        {
            throw new WorkspaceException(ex.Code, ex.Message, ex.Detail);
        }
    }
}
