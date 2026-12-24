using KanbanShift.Infrastructure;

namespace KanbanShift.Tests;

public sealed class KeyedResourcesTests
{
    [Fact]
    public async Task Waiting_and_cancelled_callers_share_one_gate_until_the_last_reference_leaves()
    {
        using var resources = new KeyedResources<SemaphoreSlim>(() => new SemaphoreSlim(1, 1), StringComparer.OrdinalIgnoreCase);
        var holder = resources.Rent("checkout");
        var gate = holder.Value;
        await gate.WaitAsync();
        using (var cancelled = resources.Rent("CHECKOUT"))
        {
            Assert.Same(gate, cancelled.Value);
            using var cancel = new CancellationTokenSource();
            var wait = cancelled.Value.WaitAsync(cancel.Token);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        }

        var waiters = Enumerable.Range(0, 50).Select(async _ =>
        {
            using var waiting = resources.Rent("checkout");
            Assert.Same(gate, waiting.Value);
            await waiting.Value.WaitAsync();
            try
            {
                using var nested = resources.Rent("checkout");
                Assert.Same(waiting.Value, nested.Value);
                await Task.Yield();
            }
            finally
            {
                waiting.Value.Release();
            }
        }).ToList();
        gate.Release();
        holder.Dispose();
        await Task.WhenAll(waiters);
        Assert.Equal(0, resources.Count);
        using var next = resources.Rent("checkout");
        Assert.NotSame(gate, next.Value);
        holder.Dispose();
        Assert.Equal(1, resources.Count);
    }
}
