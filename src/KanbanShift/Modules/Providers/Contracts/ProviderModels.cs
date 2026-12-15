namespace KanbanShift.Modules.Providers.Contracts;

/// <summary>D5: login state as reported by the CLI's own command; "expired" comes from a failing session (PoC-Claude F2).</summary>
public enum AuthState
{
    Unknown,
    LoggedOut,
    LoggedIn,
    Expired,
}

public enum ProfileAuthMode
{
    Subscription,
    ApiKey,
}

public sealed record ProviderAuthDto(AuthState State, string? Method, string? Plan, string? Account, string? Detail, long? CheckedAt);

public sealed record ModelDto(string Id, string DisplayName, bool IsDefault);

public sealed record ProfileDto(string Id, ProviderKind Provider, string Name, ProfileAuthMode AuthMode, bool HasKey, string? DefaultModel, bool IsDefault);

public sealed record ProviderStatusDto(
    ProviderKind Kind,
    string DisplayName,
    bool Installed,
    string? ExecutablePath,
    bool PathOverridden,
    string? Version,
    string VerifiedVersion,
    bool VersionVerified,
    ProviderAuthDto Auth,
    IReadOnlyList<ModelDto> Models,
    IReadOnlyList<ProfileDto> Profiles,
    string LoginCommand,
    string InstallHint,
    string? SandboxStatus,
    long? DetectedAt);

/// <summary>Everything a session needs to spawn a provider with a profile (the API key never leaves the backend).</summary>
public sealed record ResolvedProfile(
    ProviderKind Kind,
    string ExecutablePath,
    string ProfileId,
    ProfileAuthMode AuthMode,
    string? ApiKey,
    string? Model,
    string? CodexHome);

/// <summary>Public facade of the Providers module for sessions (M4) and the workflow snapshot (M5).</summary>
public interface IProviderRegistry
{
    Task<IReadOnlyList<ProviderStatusDto>> ListAsync(CancellationToken ct = default);

    Task<ProviderStatusDto> RefreshAsync(ProviderKind kind, CancellationToken ct = default);

    /// <summary>The given profile, or the provider's default profile when <paramref name="profileId"/> is null.</summary>
    Task<ResolvedProfile> ResolveAsync(ProviderKind kind, string? profileId, CancellationToken ct = default);

    /// <summary>A running session saw an authentication failure: show Re-login until the next successful check.</summary>
    Task MarkAuthExpiredAsync(ProviderKind kind, string detail, CancellationToken ct = default);
}

public sealed class ProviderException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public static class ProviderEvents
{
    public const string Changed = "ProviderChanged";
}
