namespace KanbanShift.Modules.Sessions.Contracts;

/// <summary>Validation bounds and defaults for configurable parallel-agent concurrency limits (D5, D17).</summary>
public static class ConcurrencyLimitsBounds
{
    public const int MinConcurrentAgents = 1;
    public const int MaxConcurrentAgents = 16;
    public const int DefaultConcurrentAgents = 3;

    public const int MinPerSubscription = 1;
    public const int MaxPerSubscription = 5;
    public const int DefaultPerSubscription = 3;
}

/// <summary>Effective concurrency limits persisted in <c>app_settings</c>.</summary>
public sealed record ConcurrencyLimitsDto(
    int MaxConcurrentAgents,
    int MaxPerSubscription,
    long? UpdatedAt = null);

/// <summary>Request payload for updating concurrency limits via <c>PUT /api/settings/concurrency</c>.</summary>
public sealed record UpdateConcurrencyLimitsRequest(
    int? MaxConcurrentAgents,
    int? MaxPerSubscription);

/// <summary>Context sizes the user can pick for "Auto-compact at" (D8). No choice means the CLI decides.</summary>
public static class AutoCompactChoices
{
    public static readonly IReadOnlyList<long> Tokens = [100_000, 125_000, 150_000, 175_000, 200_000, 225_000, 250_000, 300_000, 400_000, 500_000, 750_000, 1_000_000];

    public static bool IsValid(long tokens) => Tokens.Contains(tokens);

    /// <summary>The size as the chat shows it: 200K, 1M.</summary>
    public static string Label(long tokens) => tokens >= 1_000_000 ? $"{tokens / 1_000_000}M" : $"{tokens / 1_000}K";
}

/// <summary>"Auto-compact at" for every chat; <c>null</c> = the CLI decides.</summary>
public sealed record AutoCompactDto(long? ThresholdTokens);

/// <summary>D42: whether chats run in a terminal.</summary>
public sealed record TerminalChatsDto(bool Enabled);

/// <summary>
/// Public facade for application-wide settings stored in <c>app_settings</c> (owned exclusively by Sessions, D21).
/// </summary>
public interface IAppSettings
{
    private const string TerminalChatsKey = "terminal_chats";

    Task<ConcurrencyLimitsDto> GetConcurrencyLimitsAsync(CancellationToken ct = default);

    Task<ConcurrencyLimitsDto> UpdateConcurrencyLimitsAsync(int maxConcurrentAgents, int maxPerSubscription, CancellationToken ct = default);

    Task<AutoCompactDto> GetAutoCompactAsync(CancellationToken ct = default);

    /// <summary>Saves one of <see cref="AutoCompactChoices"/>, or <c>null</c> to let the CLI decide.</summary>
    Task<AutoCompactDto> UpdateAutoCompactAsync(long? thresholdTokens, CancellationToken ct = default);

    /// <summary>D42: true (the default) runs chats in a terminal when the terminal service is there.</summary>
    async Task<bool> UsesTerminalChatsAsync(CancellationToken ct = default) =>
        await GetValueAsync(TerminalChatsKey, ct).ConfigureAwait(false) != "off";

    Task SetTerminalChatsAsync(bool enabled, CancellationToken ct = default) => SetValueAsync(TerminalChatsKey, enabled ? "on" : "off", ct);

    Task<string?> GetValueAsync(string key, CancellationToken ct = default);

    Task SetValueAsync(string key, string value, CancellationToken ct = default);
}
