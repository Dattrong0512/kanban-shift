using System.Collections.Concurrent;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions.AgentSummaries;

/// <summary>
/// Coalesces and rate-limits <see cref="AgentSummaryDto"/> emissions per agent (<c>projectId:ticketId</c>) to
/// at most once per <paramref name="minInterval"/>, always scheduling a trailing flush so final completion or
/// <c>needsUser</c> transitions are never lost.
/// </summary>
internal sealed class AgentSummaryThrottler(
    TimeSpan minInterval,
    TimeProvider time,
    Action<AgentSummaryDto> emit) : IDisposable
{
    private readonly ConcurrentDictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);
    private volatile bool _disposed;

    private sealed class Bucket
    {
        public Lock Gate { get; } = new();
        public DateTimeOffset? LastEmittedAt { get; set; }
        public AgentSummaryDto? LastEmitted { get; set; }
        public AgentSummaryDto? Pending { get; set; }
        public ITimer? Timer { get; set; }
    }

    internal void Publish(AgentSummaryDto summary)
    {
        if (_disposed)
        {
            return;
        }

        var key = summary.ProjectId + ":" + summary.TicketId;
        var bucket = _buckets.GetOrAdd(key, _ => new Bucket());
        AgentSummaryDto? immediate = null;

        lock (bucket.Gate)
        {
            if (_disposed)
            {
                return;
            }

            if (bucket.Pending is null && Equals(bucket.LastEmitted, summary))
            {
                return;
            }

            var now = time.GetUtcNow();
            if (minInterval <= TimeSpan.Zero
                || bucket.LastEmittedAt is null
                || now - bucket.LastEmittedAt.Value >= minInterval)
            {
                bucket.Pending = null;
                bucket.Timer?.Dispose();
                bucket.Timer = null;
                bucket.LastEmittedAt = now;
                bucket.LastEmitted = summary;
                immediate = summary;
            }
            else
            {
                bucket.Pending = summary;
                if (bucket.Timer is null)
                {
                    var remaining = minInterval - (now - bucket.LastEmittedAt.Value);
                    if (remaining < TimeSpan.FromMilliseconds(1))
                    {
                        remaining = TimeSpan.FromMilliseconds(1);
                    }

                    bucket.Timer = time.CreateTimer(OnTrailingTimer, bucket, remaining, Timeout.InfiniteTimeSpan);
                }
            }
        }

        if (immediate is not null)
        {
            emit(immediate);
        }
    }

    private void OnTrailingTimer(object? state)
    {
        if (_disposed || state is not Bucket bucket)
        {
            return;
        }

        AgentSummaryDto? toEmit = null;
        lock (bucket.Gate)
        {
            if (_disposed)
            {
                return;
            }

            bucket.Timer?.Dispose();
            bucket.Timer = null;

            if (bucket.Pending is { } pending && !Equals(bucket.LastEmitted, pending))
            {
                bucket.Pending = null;
                bucket.LastEmittedAt = time.GetUtcNow();
                bucket.LastEmitted = pending;
                toEmit = pending;
            }
            else
            {
                bucket.Pending = null;
            }
        }

        if (toEmit is not null)
        {
            emit(toEmit);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var bucket in _buckets.Values)
        {
            lock (bucket.Gate)
            {
                bucket.Timer?.Dispose();
                bucket.Timer = null;
                bucket.Pending = null;
            }
        }

        _buckets.Clear();
    }
}
