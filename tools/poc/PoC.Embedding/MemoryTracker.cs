using System.Diagnostics;

namespace PoC.Embedding;

internal sealed class MemoryTracker : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _sampler;
    private long _peakPrivateBytes;
    private long _peakWorkingSetBytes;

    internal MemoryTracker()
    {
        SampleNow();
        _sampler = Task.Run(SampleLoopAsync);
    }

    internal static (long PrivateBytes, long WorkingSetBytes) CaptureCurrent()
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        return (process.PrivateMemorySize64, process.WorkingSet64);
    }

    internal static long CaptureProcessPeakWorkingSet()
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        return process.PeakWorkingSet64;
    }

    internal (long PeakPrivateBytes, long PeakWorkingSetBytes) SnapshotPeaks()
    {
        SampleNow();
        return (Volatile.Read(ref _peakPrivateBytes), Volatile.Read(ref _peakWorkingSetBytes));
    }

    private void SampleNow()
    {
        var (priv, ws) = CaptureCurrent();
        UpdateMax(ref _peakPrivateBytes, priv);
        UpdateMax(ref _peakWorkingSetBytes, ws);
    }

    private async Task SampleLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                SampleNow();
                await Task.Delay(10, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static void UpdateMax(ref long target, long candidate)
    {
        while (true)
        {
            var current = Volatile.Read(ref target);
            if (candidate <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref target, candidate, current) == current)
            {
                return;
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _sampler.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
        }

        _cts.Dispose();
    }
}
