namespace KanbanShift.Modules.Sessions.Contracts;

/// <summary>Project-scoped D15 permission rule with repository manifest provenance and revocation state.</summary>
public sealed record PermissionManifestRule(
    string Id,
    string ProjectId,
    PermissionRuleKind Kind,
    string Pattern,
    PermissionRuleDecision Decision,
    string Source,
    bool Enabled,
    string? SourceHash,
    long CreatedAt);

/// <summary>Reviewed repository permission rule accepted via explicit Trust and enable.</summary>
public sealed record TrustRepoPermissionRequest(
    PermissionRuleKind Kind,
    string Pattern,
    PermissionRuleDecision Decision,
    string SourceHash);

/// <summary>Public facade owned by Sessions for repository permission manifest diffing, trust, and export (D15, D21).</summary>
public interface IPermissionManifestStore
{
    Task<IReadOnlyList<PermissionManifestRule>> ListProjectRulesForManifestAsync(string projectId, CancellationToken ct = default);

    Task<PermissionRuleDto> TrustRepoRuleAsync(string projectId, TrustRepoPermissionRequest request, CancellationToken ct = default);

    Task RepinRepoRuleHashAsync(string projectId, string ruleId, string newSourceHash, CancellationToken ct = default);
}
