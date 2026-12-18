using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Sessions.Contracts;

/// <summary>Live concurrency caps shared across structured sessions and interactive terminals (D5, D17, D33).</summary>
public sealed record AgentConcurrencyLimits(int MaxConcurrent, int MaxPerSubscription);

/// <summary>
/// Supplies live concurrency limits for agents. Defaults to <c>SessionOptions</c>; persistent settings modules can
/// register an implementation backed by <c>app_settings</c> and raise <see cref="Changed"/> when limits update.
/// </summary>
public interface IAgentLimitsProvider
{
    Task<AgentConcurrencyLimits> GetLimitsAsync(CancellationToken ct = default);

    event Action? Changed;
}

public enum AgentSlotSource
{
    Session,
    Terminal,
}

public sealed record AgentSlotAcquireResult(
    bool Acquired,
    string? WaitCode,
    int ActiveTotal,
    int ActiveForProviderSubscription);

public sealed record AgentSlotSnapshot(
    int ActiveTotal,
    IReadOnlyDictionary<ProviderKind, int> ActiveSubscriptions,
    int MaxConcurrent,
    int MaxPerSubscription);

/// <summary>
/// Shared atomic slot coordinator across structured sessions (<c>SessionManager</c>) and interactive terminals
/// (<c>Modules/Terminals</c>) so global and per-subscription caps apply across both (D5, D17, D33).
/// </summary>
public interface IAgentSlotCoordinator
{
    Task<AgentSlotAcquireResult> TryAcquireAsync(
        string holderId,
        AgentSlotSource source,
        ProviderKind provider,
        bool isSubscription,
        CancellationToken ct = default);

    void Release(string holderId);

    Task<AgentSlotSnapshot> GetSnapshotAsync(CancellationToken ct = default);

    /// <summary>Raised whenever a slot is released or the configured limits change.</summary>
    event Action? CapacityChanged;

    /// <summary>Notifies waiting queues (structured sessions and interactive terminals) to re-evaluate capacity.</summary>
    void NotifyCapacityChanged();
}
