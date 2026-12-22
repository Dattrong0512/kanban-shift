namespace KanbanShift.Modules.Git.Contracts;

/// <summary>Git facade for the workflow engine (M5): ticket workspaces (BeforeTicketStart) and content fingerprints (D6).</summary>
public interface IWorkspaces
{
    Task<WorkspacePreview> PreviewAsync(string repoPath, string projectId, WorkspaceRequest request, CancellationToken ct = default);

    Task<WorkspaceResult> CreateAsync(string repoPath, string projectId, WorkspaceRequest request, CancellationToken ct = default);

    Task<Fingerprint> FingerprintAsync(string workspacePath, CancellationToken ct = default);

    /// <summary>Uncommitted changes of one file in a ticket workspace (HEAD ↔ working tree).</summary>
    Task<FileDiff> FileDiffAsync(string workspacePath, string path, DiffMode mode, string? baseRef, CancellationToken ct = default);

    /// <summary>Uncommitted changes of one file in a ticket workspace, optionally forcing large diffs.</summary>
    Task<FileDiff> FileDiffAsync(string workspacePath, string path, DiffMode mode, string? baseRef, bool force, CancellationToken ct = default);

    /// <summary>Current checked-out branch of a workspace (cached / fast disk lookup; null when detached).</summary>
    Task<string?> CurrentBranchAsync(string workspacePath, CancellationToken ct = default);

    /// <summary>Registers a workspace directory with the Git file watcher so <c>GitChanged</c> emits for <paramref name="workspaceId"/>.</summary>
    IDisposable WatchWorkspace(string projectId, string workspaceId, string path);

    /// <summary>Releases any active file watch for <paramref name="workspaceId"/>.</summary>
    void UnwatchWorkspace(string projectId, string workspaceId);

    Task<string> CompareTreesAsync(string workspacePath, string before, string after, CancellationToken ct = default);

    Task<DiffSummary> DiffSummaryAsync(string workspacePath, DiffMode mode, string? baseRef, CancellationToken ct = default);

    /// <summary>Batched tracked and untracked changes with bounded inline before/after content.</summary>
    Task<WorkspaceChangesDto> ChangesAsync(
        string workspacePath,
        DiffMode mode,
        string? baseRef,
        bool includeContent = true,
        IReadOnlyList<string>? paths = null,
        bool force = false,
        CancellationToken ct = default);

    /// <summary>Working-tree status of a ticket workspace (D26 delivery).</summary>
    Task<WorkingTreeStatus> StatusAsync(string workspacePath, CancellationToken ct = default);

    /// <summary>Local and remote branches of a repository checkout.</summary>
    Task<BranchList> BranchesAsync(string workspacePath, CancellationToken ct = default);

    /// <summary>Local and remote branches of a repository checkout, honoring an optional preferred default base branch.</summary>
    Task<BranchList> BranchesAsync(string workspacePath, string? preferredBase, CancellationToken ct = default);

    /// <summary>Resolves the recommended base branch (preferred base, then origin/HEAD, then main, then master).</summary>
    Task<string> DetectDefaultBaseAsync(string workspacePath, string? preferredBase = null, CancellationToken ct = default);

    /// <summary>Stages explicit relative file or folder paths (<c>git add --</c>).</summary>
    Task<WorkingTreeStatus> StageAsync(string workspacePath, IReadOnlyList<string> paths, CancellationToken ct = default);

    /// <summary>Unstages explicit relative file or folder paths (<c>git restore --staged --</c>).</summary>
    Task<WorkingTreeStatus> UnstageAsync(string workspacePath, IReadOnlyList<string> paths, CancellationToken ct = default);

    /// <summary>What Push would do from a ticket workspace (remote, first push or not, commits to push, secret warnings).</summary>
    Task<PublishPreview> PublishPreviewAsync(string workspacePath, CancellationToken ct = default);

    /// <summary>Commits exactly the selected paths; the repository's hooks run (no --no-verify).</summary>
    Task<CommitResult> CommitAsync(string workspacePath, string message, IReadOnlyList<string> paths, CancellationToken ct = default);

    /// <summary>Commits currently staged files; the repository's hooks run (no --no-verify).</summary>
    Task<CommitResult> CommitStagedAsync(string workspacePath, string message, CancellationToken ct = default);

    /// <summary>Generates a deterministic commit message suggestion from staged/current diff without committing (D26).</summary>
    Task<CommitMessageSuggestion> GenerateCommitMessageAsync(string workspacePath, string? ticketKey = null, string? ticketTitle = null,
        string? planSummary = null, CancellationToken ct = default);

    /// <summary><c>push -u</c> the first time, plain push afterwards; never forced (D26).</summary>
    Task<PushResult> PushAsync(string workspacePath, bool acknowledgeSecrets, string? previewToken = null, CancellationToken ct = default);

    /// <summary>Read-only pre-merge preview checking ahead/behind counts and conflicts without touching the working tree (D26).</summary>
    Task<MergePreview> PreviewMergeAsync(string repoPath, string sourceBranch, CancellationToken ct = default);

    /// <summary>Merges a local branch into the repository's current branch; refuses cleanly on dirty working trees or conflicts (D26).</summary>
    Task<MergeResult> MergeAsync(string repoPath, string sourceBranch, CancellationToken ct = default);

    /// <summary>Safely removes a merged/pushed worktree and optionally deletes its merged local branch (D26).</summary>
    Task<CleanupResult> CleanupWorkspaceAsync(string repoPath, string? worktreePath, string? branchName, bool deleteBranch = true, CancellationToken ct = default);

    /// <summary>Safely deletes a merged local branch (<c>git branch -d</c>); never force-deletes (D26).</summary>
    Task DeleteBranchAsync(string repoPath, string branchName, CancellationToken ct = default);

    /// <summary>Syncs the current branch from a target/base branch via merge or rebase; auto-aborts on conflicts (D26).</summary>
    Task<SyncResult> SyncFromBaseAsync(string workspacePath, string? baseBranch = null, string? strategy = null, bool fetchFirst = false, CancellationToken ct = default);

    /// <summary>Lists recent commits on HEAD or in <c>baseRef..HEAD</c>.</summary>
    Task<IReadOnlyList<CommitInfo>> ListCommitsAsync(string workspacePath, int limit = 15, string? baseRef = null, CancellationToken ct = default);

    /// <summary>Creates a non-destructive revert commit for a non-merge commit; auto-aborts on conflicts (D26).</summary>
    Task<RevertResult> RevertCommitAsync(string workspacePath, string sha, CancellationToken ct = default);
}

/// <summary>A workspace operation failed; <see cref="Code"/> is stable (e.g. "exists", "preview_problems").</summary>
public sealed class WorkspaceException(string code, string message, string? detail = null) : Exception(message)
{
    public string Code { get; } = code;

    public string? Detail { get; } = detail;
}
