namespace KanbanShift.Modules.Git.Contracts;

public enum FileChangeKind
{
    Staged,
    Unstaged,
    Untracked,
    Conflicted,
}

/// <param name="IndexStatus">Porcelain X (staged) status letter, '.' when unchanged.</param>
/// <param name="WorktreeStatus">Porcelain Y (unstaged) status letter, '.' when unchanged.</param>
public sealed record FileChange(string Path, string? OriginalPath, char IndexStatus, char WorktreeStatus, FileChangeKind Kind,
    bool IsNestedRepository = false)
{
    internal bool Submodule { get; init; }
}

public sealed record WorkingTreeStatus(
    string? Branch,
    bool Detached,
    string? HeadSha,
    string? Upstream,
    int Ahead,
    int Behind,
    bool HasCommits,
    IReadOnlyList<FileChange> Files,
    long? LastFetchedAt,
    bool HasRemote = true)
{
    public bool HasTrackedChanges => Files.Any(f => f.Kind != FileChangeKind.Untracked);

    public bool IsClean => Files.Count == 0;

    /// <summary>
    /// Git reports files as modified although their content did not change, for example after a rewrite with other line endings.
    /// They are left out of <see cref="Files"/>, but Git still refuses to overwrite them until the index is refreshed.
    /// </summary>
    internal bool HasStatOnlyChanges { get; init; }
}

public sealed record BranchInfo(
    string Name,
    bool IsCurrent,
    string? Upstream,
    int Ahead,
    int Behind,
    bool UpstreamGone,
    string? WorktreePath,
    long CommittedAt,
    string Subject)
{
    /// <summary>Full ref name, which no tag can shadow.</summary>
    internal string Ref { get; init; } = "";

    internal string Sha { get; init; } = "";
}

public sealed record RemoteBranchInfo(string Name, string Remote, string ShortName, bool HasLocal)
{
    internal string Ref { get; init; } = "";

    internal string Sha { get; init; } = "";
}

public sealed record BranchList(
    string? Current,
    IReadOnlyList<BranchInfo> Local,
    IReadOnlyList<RemoteBranchInfo> Remote,
    string? DefaultBase = null)
{
    /// <summary>Full ref name of <see cref="DefaultBase"/>, or null when it is not a branch.</summary>
    internal string? DefaultBaseRef { get; init; }
}

public sealed record PublishPreview(
    string Branch,
    string Remote,
    bool HasUpstream,
    bool RemoteBranchExists,
    int CommitsToPush,
    string Command,
    IReadOnlyList<string> SecretWarnings)
{
    /// <summary>True when outgoing commits could not be inspected for secrets; pushing requires explicit acknowledgement.</summary>
    public bool SecretScanFailed { get; init; }

    /// <summary>Deterministic digest of HEAD, destination ref, outgoing range, and scan outcome; binds acknowledgement to this preview.</summary>
    public string PreviewToken { get; init; } = "";
}

public sealed record PushResult(string Branch, string Remote, string Output);

public sealed record CommitResult(string Sha, string Summary, string HookOutput);

public sealed record CommitMessageSuggestion(string Message, int FileCount, bool FromStaged);

public sealed record CleanupResult(
    string? RemovedWorktreePath,
    string? DeletedBranch,
    bool WorktreeRemoved,
    bool BranchDeleted);

public record MergePreview(
    string SourceBranch,
    string TargetBranch,
    bool CanMerge,
    bool HasConflicts,
    bool AlreadyUpToDate,
    bool TargetDirty,
    int AheadCommits,
    int BehindCommits,
    IReadOnlyList<string> ConflictingFiles,
    string? Detail = null)
{
    public string? SourceSha { get; init; }
    public string? TargetSha { get; init; }
    public string? PreviewToken { get; init; }
}

public sealed record MergeResult(string SourceBranch, string TargetBranch, string HeadSha, bool AlreadyUpToDate, string Output)
{
    public CleanupResult? Cleanup { get; init; }
}

public sealed record SyncResult(
    string Branch,
    string BaseBranch,
    string Strategy,
    string HeadSha,
    bool AlreadyUpToDate,
    string Output);

public sealed record CommitInfo(
    string Sha,
    string ShortSha,
    string Subject,
    string Author,
    long CommittedAt,
    bool IsMerge);

public sealed record RevertResult(
    string RevertedSha,
    string NewHeadSha,
    string Summary,
    string Output);

public enum DiffMode
{
    Current,
    Base,
}

public sealed record DiffFile(string Path, string? OldPath, char Status, int Additions, int Deletions, bool Binary);

public sealed record DiffSummary(DiffMode Mode, string BaseRef, string? MergeBase, IReadOnlyList<DiffFile> Files, IReadOnlyList<string> Untracked);

public enum FileDiffKind
{
    File,
    NestedRepository,
    Directory,
    Symlink,
}

public sealed record FileDiff(string Path, string? OldPath, bool Binary, bool TooLarge, bool Untracked, string Patch, int Lines,
    FileDiffKind Kind = FileDiffKind.File);

public sealed record WorkspaceFileChangeDto(
    string Path,
    string? OldPath,
    string Status,
    FileDiffKind Kind,
    bool Untracked,
    bool Staged,
    bool Unstaged,
    bool Binary,
    bool TooLarge,
    bool ContentOmitted,
    int Additions,
    int Deletions,
    string? OldContent,
    string? NewContent);

public sealed record WorkspaceChangesDto(
    DiffMode Mode,
    string BaseRef,
    string? MergeBaseSha,
    string? HeadSha,
    long Generation,
    int TotalFiles,
    int TotalAdditions,
    int TotalDeletions,
    long ContentBudgetBytes,
    long ContentUsedBytes,
    IReadOnlyList<WorkspaceFileChangeDto> Files);

public sealed record LargeFile(string Path, long Bytes);

public sealed record Fingerprint(string Tree, long ComputedAt, IReadOnlyList<LargeFile> LargeUntracked);

public sealed record WorktreeInfo(string Path, string? Branch, string? HeadSha, bool IsMain, bool Locked, bool Prunable, string? LockReason = null,
    bool Bare = false);

public enum WorkspaceMode
{
    Worktree,
    LocalBranch,
}

public sealed record WorkspaceRequest(
    string IssueKey,
    string? Title,
    WorkspaceMode Mode,
    string? BaseBranch,
    bool ReuseExisting,
    string? BranchName = null,
    string? DefaultBaseBranch = null);

public sealed record WorkspacePreview(
    string Branch,
    string Path,
    WorkspaceMode Mode,
    string? BaseBranch,
    bool BranchExists,
    bool PathExists,
    string? BranchCheckedOutAt,
    bool CanReuse,
    bool MainTreeDirty,
    IReadOnlyList<string> Commands,
    IReadOnlyList<string> Problems,
    string? BaseSha = null,
    bool Unborn = false);

public sealed record WorkspaceResult(
    string Branch,
    string Path,
    WorkspaceMode Mode,
    bool Reused,
    string? BaseBranch = null,
    string? BaseSha = null);
