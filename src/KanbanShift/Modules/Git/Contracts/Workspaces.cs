namespace KanbanShift.Modules.Git.Contracts;

/// <summary>Git facade for the workflow engine (M5): ticket workspaces (BeforeTicketStart) and content fingerprints (D6).</summary>
public interface IWorkspaces
{
    Task<WorkspacePreview> PreviewAsync(string repoPath, string projectId, WorkspaceRequest request, CancellationToken ct = default);

    Task<WorkspaceResult> CreateAsync(string repoPath, string projectId, WorkspaceRequest request, CancellationToken ct = default);

    Task<Fingerprint> FingerprintAsync(string workspacePath, CancellationToken ct = default);

    /// <summary>Uncommitted changes of one file in a ticket workspace (HEAD ↔ working tree).</summary>
    Task<FileDiff> FileDiffAsync(string workspacePath, string path, CancellationToken ct = default);
}

/// <summary>A workspace operation failed; <see cref="Code"/> is stable (e.g. "exists", "preview_problems").</summary>
public sealed class WorkspaceException(string code, string message, string? detail = null) : Exception(message)
{
    public string Code { get; } = code;

    public string? Detail { get; } = detail;
}
