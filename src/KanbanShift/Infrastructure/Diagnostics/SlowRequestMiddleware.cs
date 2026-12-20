using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Infrastructure.Diagnostics;

/// <summary>Record aggregate waits without retaining request data in background tasks.</summary>
internal sealed class RequestTiming(TimeProvider time)
{
    private static readonly AsyncLocal<RequestTiming?> Current = new();
    private long _lockTicks;
    private long _databaseTicks;

    public TimeSpan LockWait => TimeSpan.FromTicks(Interlocked.Read(ref _lockTicks));
    public TimeSpan DatabaseWait => TimeSpan.FromTicks(Interlocked.Read(ref _databaseTicks));

    internal static RequestTiming? Active
    {
        get => Current.Value;
        set => Current.Value = value;
    }

    internal static async Task WaitForLockAsync(SemaphoreSlim gate, CancellationToken ct = default)
    {
        using var scope = new Measurement(Active, database: false);
        await gate.WaitAsync(ct).ConfigureAwait(false);
    }

    internal static Measurement Database() => new(Active, database: true);

    internal readonly struct Measurement(RequestTiming? timing, bool database) : IDisposable
    {
        private readonly long _start = timing?.Clock.GetTimestamp() ?? 0;

        public void Dispose()
        {
            if (timing is null)
            {
                return;
            }

            var ticks = timing.Clock.GetElapsedTime(_start).Ticks;
            if (database)
            {
                Interlocked.Add(ref timing._databaseTicks, ticks);
            }
            else
            {
                Interlocked.Add(ref timing._lockTicks, ticks);
            }
        }
    }

    private TimeProvider Clock => time;
}

internal sealed class SlowRequestMiddleware(RequestDelegate next, TimeProvider time, ILogger<SlowRequestMiddleware> log)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var start = time.GetTimestamp();
        var timing = new RequestTiming(time);
        var previous = RequestTiming.Active;
        RequestTiming.Active = timing;
        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            RequestTiming.Active = previous;
            var elapsed = time.GetElapsedTime(start);
            if (elapsed > TimeSpan.FromSeconds(2) && context.Response.StatusCode != StatusCodes.Status101SwitchingProtocols)
            {
                // Only log the route template. URL segments, query strings, headers and bodies can contain secrets.
                var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "(unmatched)";
                var method = context.Request.Method switch
                {
                    "GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD" or "OPTIONS" => context.Request.Method,
                    _ => "OTHER",
                };
                log.LogWarning("Slow request {Method} {Route} took {ElapsedMs} ms (lock wait {LockMs} ms, database wait {DatabaseMs} ms).",
                    method, route, (long)elapsed.TotalMilliseconds, (long)timing.LockWait.TotalMilliseconds, (long)timing.DatabaseWait.TotalMilliseconds);
            }
        }
    }
}
