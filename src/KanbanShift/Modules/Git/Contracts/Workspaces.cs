namespace KanbanShift.Modules.Git.Contracts;

/// <summary>Git facade for the workflow engine (M5): ticket workspaces (BeforeTicketStart) and content fingerprints (D6).</summary>
public interface IWorkspaces
{
    Task<WorkspacePreview> PreviewAsync(string repoPath, string projectId, WorkspaceRequest request, CancellationToken ct = default);

    Task<WorkspaceResult> CreateAsync(string repoPath, string projectId, WorkspaceRequest request, CancellationToken ct = default);

    Task<Fingerprint> FingerprintAsync(string workspacePath, CancellationToken ct = default);

    /// <summary>Uncommitted changes of one file in a ticket workspace (HEAD ↔ working tree).</summary>
    Task<FileDiff> FileDiffAsync(string workspacePath, string path, DiffMode mode, string? baseRef, CancellationToken ct = default);

    Task<string> CompareTreesAsync(string workspacePath, string before, string after, CancellationToken ct = default);

    Task<DiffSummary> DiffSummaryAsync(string workspacePath, DiffMode mode, string? baseRef, CancellationToken ct = default);

    /// <summary>Working-tree status of a ticket workspace (D26 delivery).</summary>
    Task<WorkingTreeStatus> StatusAsync(string workspacePath, CancellationToken ct = default);

    /// <summary>What Push would do from a ticket workspace (remote, first push or not, commits to push, secret warnings).</summary>
    Task<PublishPreview> PublishPreviewAsync(string workspacePath, CancellationToken ct = default);

    /// <summary>Commits exactly the selected paths; the repository's hooks run (no --no-verify).</summary>
    Task<CommitResult> CommitAsync(string workspacePath, string message, IReadOnlyList<string> paths, CancellationToken ct = default);

    /// <summary><c>push -u</c> the first time, plain push afterwards; never forced (D26).</summary>
    Task<PushResult> PushAsync(string workspacePath, bool acknowledgeSecrets, string? previewToken = null, CancellationToken ct = default);
}

/// <summary>A workspace operation failed; <see cref="Code"/> is stable (e.g. "exists", "preview_problems").</summary>
public sealed class WorkspaceException(string code, string message, string? detail = null) : Exception(message)
{
    public string Code { get; } = code;

    public string? Detail { get; } = detail;
}
