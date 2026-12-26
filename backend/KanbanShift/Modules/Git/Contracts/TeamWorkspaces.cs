namespace KanbanShift.Modules.Git.Contracts;

/// <summary>
/// D38: Git for an agent team. The files of a ticket's workspace are stored as hidden commits below <see cref="TeamGitNames.RefPrefix"/>, each
/// worker gets its own detached worktree, and the results are merged back into the files of the workspace. The index, <c>HEAD</c> and the branches
/// of the repository never change.
/// <para>
/// Failures throw <see cref="WorkspaceException"/>. Its codes: <c>worktree_failed</c>, <c>worker_incomplete</c> (the folder is not a complete
/// worktree of this run), <c>nested_repository</c> (the agent created a repository inside its folder, so its files cannot be stored),
/// <c>stale_result</c> (a result does not start at the snapshot), <c>merge_failed</c>, <c>integrate_failed</c>, and those of the other Git calls,
/// such as <c>fingerprint_failed</c>, <c>index_locked</c>, <c>git_timeout</c> and <c>git_missing</c>.
/// </para>
/// </summary>
public interface ITeamWorkspaces
{
    /// <summary>Stores the current files of the workspace, with uncommitted and untracked ones but without ignored ones.</summary>
    Task<TeamSnapshot> SnapshotAsync(string workspacePath, string runId, CancellationToken ct = default);

    /// <summary>
    /// Creates the worktree of one worker from the snapshot and returns its folder. A folder that this run already made for the position is replaced,
    /// so a second try starts clean.
    /// </summary>
    Task<string> CreateWorkerAsync(string workspacePath, string runId, int position, string snapshotCommit, CancellationToken ct = default);

    /// <summary>Stores what a worker left in its folder. The files are computed here and never taken from the agent's answer.</summary>
    Task<WorkerResult> CaptureAsync(string workerPath, string runId, int position, string snapshotCommit, CancellationToken ct = default);

    /// <summary>
    /// Merges finished results into one commit for a worker that builds on them. No file of the user is touched. The worker then starts from
    /// <see cref="CombinedResult.Commit"/> instead of the snapshot.
    /// </summary>
    Task<CombinedResult> CombineAsync(string repoPath, string runId, int position, string snapshotCommit, IReadOnlyList<string> resultCommits,
        CancellationToken ct = default);

    /// <summary>
    /// Merges the results in the given order into the files of the workspace. Changes the user made since the snapshot are kept. A conflict leaves
    /// its markers in the file. When the merge cannot be written, the files are as before. A second call with the same results, for example after the
    /// app stopped halfway, only adds what is missing.
    /// </summary>
    Task<IntegrationResult> IntegrateAsync(string workspacePath, string runId, string snapshotCommit, IReadOnlyList<string> resultCommits,
        CancellationToken ct = default);

    /// <summary>Those of the given files that still contain conflict markers of an integration.</summary>
    Task<IReadOnlyList<string>> UnresolvedAsync(string workspacePath, IReadOnlyList<string> paths, CancellationToken ct = default);

    /// <summary>
    /// Removes the worktrees of a run, and its stored commits unless <paramref name="keepResults"/> is set. A folder that is in use is left for the
    /// next clean-up; that is not an error.
    /// </summary>
    Task RemoveAsync(string repoPath, string runId, bool keepResults, CancellationToken ct = default);

    /// <summary>
    /// Removes what crashed or finished runs left in this repository, except the runs in <paramref name="keepRunIds"/> and those that started since
    /// the app did. It only touches worktrees and refs that this app created.
    /// </summary>
    Task CleanUpAsync(string repoPath, IReadOnlyCollection<string> keepRunIds, CancellationToken ct = default);
}

/// <summary>The stored files of a workspace. The tree is the same value as the workspace's fingerprint (D6).</summary>
public sealed record TeamSnapshot(string Commit, string Tree);

/// <summary>A worker's result and the paths that differ from the snapshot.</summary>
public sealed record WorkerResult(string Commit, IReadOnlyList<string> Files);

/// <summary>Several results in one commit, and the paths where they conflict.</summary>
public sealed record CombinedResult(string Commit, IReadOnlyList<string> Conflicts);

/// <summary>What a merge did to the workspace.</summary>
/// <param name="Files">The paths that the merge changed.</param>
/// <param name="Conflicts">
/// The paths that an agent has to look at. Not all of them contain markers: a binary file, a file that one side deleted, or a name that the workspace
/// cannot hold keeps the version of the ticket.
/// </param>
public sealed record IntegrationResult(IReadOnlyList<string> Files, IReadOnlyList<string> Conflicts);
