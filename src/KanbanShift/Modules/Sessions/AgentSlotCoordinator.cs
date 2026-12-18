using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions;

internal sealed class SessionOptionsLimitsProvider(SessionOptions options) : IAgentLimitsProvider
{
    public event Action? Changed
    {
        add { }
        remove { }
    }

    public Task<AgentConcurrencyLimits> GetLimitsAsync(CancellationToken ct = default) =>
        Task.FromResult(new AgentConcurrencyLimits(
            Math.Max(1, options.MaxConcurrent),
            Math.Max(1, options.MaxPerSubscriptionProvider)));
}

/// <summary>Atomic in-memory slot table shared by <see cref="SessionManager"/> and the Terminals module (D5, D17, D33).</summary>
internal sealed class AgentSlotCoordinator : IAgentSlotCoordinator, IDisposable
{
    private readonly record struct SlotEntry(AgentSlotSource Source, ProviderKind Provider, bool IsSubscription);

    private readonly IAgentLimitsProvider _limitsProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, SlotEntry> _slots = new(StringComparer.Ordinal);
    private int _disposed;

    public AgentSlotCoordinator(IAgentLimitsProvider limitsProvider)
    {
        _limitsProvider = limitsProvider;
        _limitsProvider.Changed += NotifyCapacityChanged;
    }

    public event Action? CapacityChanged;

    public async Task<AgentSlotAcquireResult> TryAcquireAsync(
        string holderId,
        AgentSlotSource source,
        ProviderKind provider,
        bool isSubscription,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var limits = await _limitsProvider.GetLimitsAsync(ct).ConfigureAwait(false);
            var maxConcurrent = Math.Max(1, limits.MaxConcurrent);
            var maxPerSubscription = Math.Max(1, limits.MaxPerSubscription);

            var activeTotal = _slots.Count;
            var activeForProvider = CountSubscriptions(provider);
            if (_slots.ContainsKey(holderId))
            {
                return new AgentSlotAcquireResult(true, null, activeTotal, activeForProvider);
            }

            if (activeTotal >= maxConcurrent)
            {
                return new AgentSlotAcquireResult(false, SessionQueueCodes.ConcurrencyLimit, activeTotal, activeForProvider);
            }

            if (isSubscription && activeForProvider >= maxPerSubscription)
            {
                return new AgentSlotAcquireResult(false, SessionQueueCodes.SubscriptionLimit, activeTotal, activeForProvider);
            }

            _slots[holderId] = new SlotEntry(source, provider, isSubscription);
            return new AgentSlotAcquireResult(
                true,
                null,
                activeTotal + 1,
                isSubscription ? activeForProvider + 1 : activeForProvider);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Release(string holderId)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var removed = false;
        _gate.Wait();
        try
        {
            removed = _slots.Remove(holderId);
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

    public async Task<AgentSlotSnapshot> GetSnapshotAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var limits = await _limitsProvider.GetLimitsAsync(ct).ConfigureAwait(false);
            var byProvider = new Dictionary<ProviderKind, int>();
            foreach (var entry in _slots.Values)
            {
                if (!entry.IsSubscription)
                {
                    continue;
                }

                byProvider[entry.Provider] = byProvider.TryGetValue(entry.Provider, out var current) ? current + 1 : 1;
            }

            return new AgentSlotSnapshot(
                _slots.Count,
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

        _limitsProvider.Changed -= NotifyCapacityChanged;
        _gate.Dispose();
    }

    private int CountSubscriptions(ProviderKind provider)
    {
        var count = 0;
        foreach (var entry in _slots.Values)
        {
            if (entry.IsSubscription && entry.Provider == provider)
            {
                count++;
            }
        }

        return count;
    }
}
