using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Sessions.Contracts;

/// <summary>Live concurrency caps shared across structured agent sessions and interactive terminals (D5, D17, D33).</summary>
public sealed record AgentConcurrencyLimits(
    int MaxConcurrent,
    int MaxPerSubscription);

/// <summary>
/// Live provider of concurrency limits (D5, D17). Backed by <see cref="IAppSettings"/> (<c>app_settings</c>)
/// so changes take effect immediately across both <c>Sessions</c> and <c>Terminals</c>.
/// </summary>
public interface IAgentLimitsProvider
{
    event Action? Changed;

    Task<AgentConcurrencyLimits> GetLimitsAsync(CancellationToken ct = default);
}

public enum AgentSlotSource
{
    Session,
    Terminal,
}

public sealed record AgentSlotSnapshot(
    int ActiveTotal,
    IReadOnlyDictionary<ProviderKind, int> ActiveSubscriptions,
    int MaxConcurrent,
    int MaxPerSubscription)
{
    public int ActiveSubscriptionCount(ProviderKind provider) =>
        ActiveSubscriptions.TryGetValue(provider, out var count) ? count : 0;
}

public sealed record AgentSlotAcquireResult(
    bool Acquired,
    string? WaitCode,
    int ActiveTotal,
    int ActiveForProviderSubscription);

/// <summary>
/// Shared atomic slot and per-subscription coordinator for both structured agent sessions (<c>SessionManager</c>)
/// and interactive terminals (<c>Modules/Terminals</c>) (D5, D17, D33).
/// </summary>
public interface IAgentSlotCoordinator
{
    /// <summary>Fires whenever a slot is released or concurrency limits change.</summary>
    event Action? CapacityChanged;

    Task<AgentSlotAcquireResult> TryAcquireAsync(
        string holderId,
        AgentSlotSource source,
        ProviderKind provider,
        bool isSubscription,
        CancellationToken ct = default);

    void Release(string holderId);

    /// <summary>
    /// Atomically transfers an active slot from <paramref name="fromHolderId"/> to <paramref name="toHolderId"/>
    /// without firing <see cref="CapacityChanged"/> so atomic terminal replacement cannot lose its slot.
    /// </summary>
    Task<bool> TryTransferAsync(
        string fromHolderId,
        string toHolderId,
        AgentSlotSource source,
        ProviderKind provider,
        bool isSubscription,
        CancellationToken ct = default) =>
        Task.FromResult(false);

    Task<AgentSlotSnapshot> GetSnapshotAsync(CancellationToken ct = default);

    /// <summary>Notifies waiting queues (structured sessions and interactive terminals) to re-evaluate capacity.</summary>
    void NotifyCapacityChanged();
}
