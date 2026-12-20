using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions;

/// <summary>
/// Atomic in-memory coordinator for active agent slots and per-subscription counts shared by
/// <see cref="SessionManager"/> and interactive terminals (D5, D17, D33).
/// </summary>
internal sealed class AgentSlotCoordinator : IAgentSlotCoordinator, IDisposable
{
    private readonly IAgentLimitsProvider _limits;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, SlotLease> _active = new(StringComparer.Ordinal);
    private int _disposed;

    private sealed record SlotLease(string HolderId, AgentSlotSource Source, ProviderKind Provider, bool IsSubscription);

    public event Action? CapacityChanged;

    public AgentSlotCoordinator(IAgentLimitsProvider limits)
    {
        _limits = limits;
        _limits.Changed += NotifyCapacityChanged;
    }

    public async Task<AgentSlotAcquireResult> TryAcquireAsync(
        string holderId,
        AgentSlotSource source,
        ProviderKind provider,
        bool isSubscription,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(holderId);

        await RequestTiming.WaitForLockAsync(_gate, ct).ConfigureAwait(false);
        try
        {
            var limits = await _limits.GetLimitsAsync(ct).ConfigureAwait(false);
            var maxConcurrent = Math.Max(1, limits.MaxConcurrent);
            var maxPerSubscription = Math.Max(1, limits.MaxPerSubscription);
            var activeForProviderSub = CountProviderSubscription(provider);

            if (_active.ContainsKey(holderId))
            {
                return new AgentSlotAcquireResult(true, null, _active.Count, activeForProviderSub);
            }

            if (_active.Count >= maxConcurrent)
            {
                return new AgentSlotAcquireResult(false, SessionQueueCodes.ConcurrencyLimit, _active.Count, activeForProviderSub);
            }

            if (isSubscription && activeForProviderSub >= maxPerSubscription)
            {
                return new AgentSlotAcquireResult(false, SessionQueueCodes.SubscriptionLimit, _active.Count, activeForProviderSub);
            }

            _active[holderId] = new SlotLease(holderId, source, provider, isSubscription);
            var nextProviderSub = isSubscription ? activeForProviderSub + 1 : activeForProviderSub;
            return new AgentSlotAcquireResult(true, null, _active.Count, nextProviderSub);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Release(string holderId)
    {
        if (string.IsNullOrWhiteSpace(holderId) || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        bool removed;
        _gate.Wait();
        try
        {
            removed = _active.Remove(holderId);
        }
        finally
        {
            _gate.Release();
        }

        if (removed)
        {
            NotifyCapacityChanged();
        }
    }

    public async Task<bool> TryTransferAsync(
        string fromHolderId,
        string toHolderId,
        AgentSlotSource source,
        ProviderKind provider,
        bool isSubscription,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(fromHolderId) || string.IsNullOrWhiteSpace(toHolderId) || Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        await RequestTiming.WaitForLockAsync(_gate, ct).ConfigureAwait(false);
        try
        {
            if (!_active.TryGetValue(fromHolderId, out var current))
            {
                return false;
            }

            var limits = await _limits.GetLimitsAsync(ct).ConfigureAwait(false);
            var maxPerSubscription = Math.Max(1, limits.MaxPerSubscription);
            var activeForProviderSub = CountProviderSubscription(provider);
            if (current.IsSubscription && current.Provider == provider)
            {
                activeForProviderSub = Math.Max(0, activeForProviderSub - 1);
            }

            if (isSubscription && activeForProviderSub >= maxPerSubscription)
            {
                return false;
            }

            _active.Remove(fromHolderId);
            _active[toHolderId] = new SlotLease(toHolderId, source, provider, isSubscription);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AgentSlotSnapshot> GetSnapshotAsync(CancellationToken ct = default)
    {
        await RequestTiming.WaitForLockAsync(_gate, ct).ConfigureAwait(false);
        try
        {
            var limits = await _limits.GetLimitsAsync(ct).ConfigureAwait(false);
            var byProvider = new Dictionary<ProviderKind, int>();
            foreach (var lease in _active.Values)
            {
                if (!lease.IsSubscription)
                {
                    continue;
                }

                byProvider.TryGetValue(lease.Provider, out var current);
                byProvider[lease.Provider] = current + 1;
            }

            return new AgentSlotSnapshot(
                _active.Count,
                byProvider,
                Math.Max(1, limits.MaxConcurrent),
                Math.Max(1, limits.MaxPerSubscription));
        }
        finally
        {
            _gate.Release();
        }
    }

    public void NotifyCapacityChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        CapacityChanged?.Invoke();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _limits.Changed -= NotifyCapacityChanged;
        _gate.Dispose();
    }

    private int CountProviderSubscription(ProviderKind provider)
    {
        var count = 0;
        foreach (var lease in _active.Values)
        {
            if (lease.IsSubscription && lease.Provider == provider)
            {
                count++;
            }
        }

        return count;
    }
}
