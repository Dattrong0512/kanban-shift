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

/// <summary>Reasoning effort levels are CLI words such as minimal, low, medium, high, xhigh, max, ultra or persistent; anything else is rejected.</summary>
public static class EffortLevels
{
    public static bool IsValid(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 16)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (c is < 'a' or > 'z')
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// A model the CLI offers, with the reasoning effort levels it accepts (empty = no effort choice), default level, and optional description.
/// <see cref="ResolvedId"/> is the full id behind an alias such as <c>opus</c>. <see cref="Older"/> means the same list has a newer
/// generation of this family, or the provider replaced the model. Pickers prioritize current models.
/// </summary>
public sealed record ModelDto(
    string Id,
    string DisplayName,
    bool IsDefault,
    IReadOnlyList<string>? Efforts = null,
    string? DefaultEffort = null,
    string? Description = null,
    string? ResolvedId = null,
    bool Older = false);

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
    long? DetectedAt,
    ProviderQuotaDto? Quota = null,
    IReadOnlyList<ApprovalMode>? SupportedApprovalModes = null)
{
    /// <summary>What to do when the installed CLI is too old for the newest models. Null when it has them.</summary>
    public string? ModelNotice { get; init; }
}

/// <summary>An agent and the models that its CLI lists, for every provider. A CLI that lists nothing has no models here.</summary>
public sealed record AgentModelsDto(ProviderKind Kind, string Name, IReadOnlyList<ModelDto> Models);

/// <summary>One usage window of a subscription (e.g. 5h, 7d); <see cref="ResetsAt"/> in Unix ms.</summary>
public sealed record QuotaWindowDto(string Name, double UsedPercent, long? ResetsAt, bool Limited);

/// <summary>
/// D5: subscription quota as last reported by the CLI (Claude <c>rate_limit_event</c>, Codex <c>account/rateLimits</c>).
/// <see cref="Limited"/> = the provider is refusing requests until <see cref="ResetsAt"/>.
/// </summary>
public sealed record ProviderQuotaDto(IReadOnlyList<QuotaWindowDto> Windows, bool Limited, long? ResetsAt, bool UsingOverage, string? Plan, long UpdatedAt);

public static class ProviderEnvironment
{
    /// <summary>The variable in which Claude Code expects the token from <c>claude setup-token</c>.</summary>
    public const string ClaudeLongLivedToken = "CLAUDE_CODE_OAUTH_TOKEN";
}

/// <summary>Everything a session needs to spawn a provider with a profile (the API key never leaves the backend).</summary>
public sealed record ResolvedProfile(
    ProviderKind Kind,
    string ExecutablePath,
    string ProfileId,
    ProfileAuthMode AuthMode,
    string? ApiKey,
    string? Model,
    string? CodexHome,
    string? ProviderHome = null)
{
    /// <summary>D5: the sign-in from the user's own CLI settings or the long-lived one, as variables for the CLI process. Holds a token: never log it or write it to the database.</summary>
    public IReadOnlyDictionary<string, string>? SignInEnvironment { get; init; }
}

/// <summary>Public facade of the Providers module for sessions (M4) and the workflow snapshot (M5).</summary>
public interface IProviderRegistry
{
    Task<IReadOnlyList<ProviderStatusDto>> ListAsync(CancellationToken ct = default);

    /// <summary>The models of the agent, also for Gemini, which has no <see cref="ProviderStatusDto"/>.</summary>
    Task<AgentModelsDto> ModelsAsync(ProviderKind kind, CancellationToken ct = default);

    Task<ProviderStatusDto> RefreshAsync(ProviderKind kind, CancellationToken ct = default);

    /// <summary>The given profile, or the provider's default profile when <paramref name="profileId"/> is null.</summary>
    Task<ResolvedProfile> ResolveAsync(ProviderKind kind, string? profileId, CancellationToken ct = default);

    /// <summary>A running session saw an authentication failure: show Re-login until the next successful check.</summary>
    Task MarkAuthExpiredAsync(ProviderKind kind, string detail, CancellationToken ct = default);

    /// <summary>Lightweight sign-in check without running heavy model discovery probes (D5).</summary>
    Task<ProviderStatusDto> CheckAuthAsync(ProviderKind kind, CancellationToken ct = default) => RefreshAsync(kind, ct);

    /// <summary>A real agent turn succeeded: clears a previously observed runtime auth expiry.</summary>
    Task MarkAuthConfirmedAsync(ProviderKind kind, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>A running session reported the subscription quota; kept so Settings and the chat can show it.</summary>
    Task ReportQuotaAsync(ProviderKind kind, ProviderQuotaDto quota, CancellationToken ct = default);
}

public sealed class ProviderException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public static class ProviderEvents
{
    public const string Changed = "ProviderChanged";
}
