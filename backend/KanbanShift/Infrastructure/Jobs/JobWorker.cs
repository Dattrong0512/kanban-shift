using KanbanShift.Infrastructure.Redaction;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Infrastructure.Jobs;

/// <summary>Claims due jobs and runs them with bounded concurrency per kind.</summary>
public sealed class JobWorker(JobQueue queue, JobSignal signal, IEnumerable<IJobHandler> handlers, SecretRedactor redactor,
    ILogger<JobWorker> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(15);
    private readonly Dictionary<string, IJobHandler> _handlers = handlers.ToDictionary(h => h.Kind, StringComparer.Ordinal);
    private readonly Dictionary<string, int> _running = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await queue.RecoverAbandonedAsync(stoppingToken).ConfigureAwait(false);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var started = 0;
                while (await TryStartOneAsync(stoppingToken).ConfigureAwait(false))
                {
                    started++;
                }

                if (started == 0)
                {
                    await signal.WaitAsync(PollInterval, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError("Job loop failed: {Error}", redactor.Redact(ex.Message));
                await Task.Delay(PollInterval, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> TryStartOneAsync(CancellationToken ct)
    {
        string[] free;
        lock (_gate)
        {
            free = _handlers.Values.Where(h => _running.GetValueOrDefault(h.Kind) < h.MaxConcurrency).Select(h => h.Kind).ToArray();
        }

        var job = await queue.ClaimAsync(free, Lease, ct).ConfigureAwait(false);
        if (job is null)
        {
            return false;
        }

        lock (_gate)
        {
            _running[job.Kind] = _running.GetValueOrDefault(job.Kind) + 1;
        }

        _ = Task.Run(() => RunAsync(job, ct), CancellationToken.None);
        return true;
    }

    private async Task RunAsync(Job job, CancellationToken ct)
    {
        try
        {
            await _handlers[job.Kind].HandleAsync(job, ct).ConfigureAwait(false);
            await queue.CompleteAsync(job.Id, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var error = redactor.Redact(ex.Message);
            logger.LogWarning("Job {Kind} {Id} attempt {Attempt} failed: {Error}", job.Kind, job.Id, job.Attempts, error);
            await queue.FailAsync(job, error, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _running[job.Kind]--;
            }

            signal.Notify();
        }
    }
}
