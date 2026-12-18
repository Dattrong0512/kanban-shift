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

/// <summary>
/// Public facade for application-wide settings stored in <c>app_settings</c> (owned exclusively by Sessions, D21).
/// </summary>
public interface IAppSettings
{
    /// <summary>Raised immediately after concurrency limits are updated and committed.</summary>
    event Action<ConcurrencyLimitsDto>? ConcurrencyLimitsChanged;

    Task<ConcurrencyLimitsDto> GetConcurrencyLimitsAsync(CancellationToken ct = default);

    Task<ConcurrencyLimitsDto> UpdateConcurrencyLimitsAsync(int maxConcurrentAgents, int maxPerSubscription, CancellationToken ct = default);

    Task<string?> GetValueAsync(string key, CancellationToken ct = default);

    Task SetValueAsync(string key, string value, CancellationToken ct = default);
}
