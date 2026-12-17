namespace KanbanShift.Modules.Workflow.Contracts;

/// <summary>Project verification command with repository manifest provenance for suggestion diffing and export.</summary>
public sealed record VerificationManifestCommand(
    string Id,
    string Name,
    string Command,
    string Cwd,
    int TimeoutSeconds,
    bool Required,
    string Source,
    string Status,
    string? SourceHash);

/// <summary>Reviewed repository verification command accepted via explicit Trust and enable.</summary>
public sealed record TrustRepoVerificationRequest(
    string Name,
    string Command,
    string Cwd,
    int TimeoutSeconds,
    bool Required,
    string SourceHash);

/// <summary>Public facade owned by Workflow for repository verification manifest diffing, trust, and export (D10, D21).</summary>
public interface IVerificationManifestStore
{
    Task<IReadOnlyList<VerificationManifestCommand>> ListForManifestAsync(string projectId, CancellationToken ct = default);

    Task<VerificationCommandDto> TrustRepoCommandAsync(string projectId, TrustRepoVerificationRequest request, CancellationToken ct = default);

    Task RepinRepoCommandHashAsync(string projectId, string commandId, string newSourceHash, CancellationToken ct = default);
}
