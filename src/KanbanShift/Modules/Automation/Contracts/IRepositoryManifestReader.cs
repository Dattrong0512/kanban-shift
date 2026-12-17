namespace KanbanShift.Modules.Automation.Contracts;

/// <summary>Validated verification command suggestion read from <c>.kanbanshift/verification.json</c> at the project repository root.</summary>
public sealed record RepoVerificationSuggestion(
    string Name,
    string Command,
    string Cwd,
    int TimeoutSeconds,
    bool Required,
    string SourceHash);

/// <summary>Validated project permission rule suggestion read from <c>.kanbanshift/permissions.json</c> at the project repository root.</summary>
public sealed record RepoPermissionSuggestion(
    string Decision,
    string Kind,
    string Pattern,
    string SourceHash);

/// <summary>
/// Read-only repository manifest verifier exposed to Workflow and Sessions so repo-sourced verification commands
/// and permission rules automatically revoke when <c>.kanbanshift/</c> files change or are deleted (D10, D15, D25).
/// </summary>
public interface IRepositoryManifestReader
{
    Task<IReadOnlyList<RepoVerificationSuggestion>> ReadValidVerificationSuggestionsAsync(string projectId, CancellationToken ct = default);

    Task<IReadOnlyList<RepoPermissionSuggestion>> ReadValidPermissionSuggestionsAsync(string projectId, CancellationToken ct = default);
}
