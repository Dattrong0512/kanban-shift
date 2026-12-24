using KanbanShift.Infrastructure;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Providers;

/// <summary>
/// D5: notices a sign-in, sign-out or account change made with a CLI, without the user pressing Refresh. Every change of the
/// CLI's sign-in file restarts a short quiet period (a sign-in writes it several times); then the CLI itself is asked.
/// </summary>
internal sealed class SignInWatcher(
    ISignInFiles files,
    ProviderService providers,
    AdditionalCli additional,
    ProviderOptions options,
    AppPaths paths,
    TimeProvider time,
    ILogger<SignInWatcher> log) : IHostedService, IDisposable
{
    private readonly Lock _sync = new();
    private readonly List<IDisposable> _watches = [];
    private readonly Dictionary<ProviderKind, ITimer> _timers = [];
    private bool _stopped;
    private SignInFileStamp[] _geminiFiles = [];

    private SignInFileStamp[] GeminiSnapshot() =>
        [.. SignInPaths.For(ProviderKind.GeminiCli, options, paths).Select(files.Stat)];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _geminiFiles = GeminiSnapshot();
        foreach (var kind in Enum.GetValues<ProviderKind>())
        {
            _timers[kind] = time.CreateTimer(_ => _ = RecheckAsync(kind), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            foreach (var path in SignInPaths.For(kind, options, paths))
            {
                _watches.Add(files.Watch(path, () => Signal(kind)));
            }

            if (kind == ProviderKind.ClaudeCode && SignInPaths.ClaudeSettings(options) is { } settings)
            {
                _watches.Add(files.Watch(settings, () => Signal(kind)));
            }
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
        }

        foreach (var watch in _watches)
        {
            watch.Dispose();
        }

        foreach (var timer in _timers.Values)
        {
            timer.Dispose();
        }
    }

    private void Signal(ProviderKind kind)
    {
        lock (_sync)
        {
            if (!_stopped)
            {
                _timers[kind].Change(options.SignInQuietPeriod, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private async Task RecheckAsync(ProviderKind kind)
    {
        try
        {
            if (kind == ProviderKind.GeminiCli)
            {
                // Creating the isolated home also triggers a watcher. Only a real file transition indicates sign-out.
                var current = GeminiSnapshot();
                lock (_sync)
                {
                    if (_stopped || current.SequenceEqual(_geminiFiles))
                    {
                        return;
                    }

                    _geminiFiles = current;
                }

                await additional.SetSignInRequiredAsync(!Array.Exists(current, stamp => stamp.Exists)).ConfigureAwait(false);
            }
            else
            {
                await providers.RecheckSignInAsync(kind).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Application shutdown.
        }
        catch (Exception ex)
        {
            log.LogWarning("Sign-in check for {Kind} did not complete: {Type}", ProviderWireNames.ToWireName(kind), ex.GetType().Name);
        }
    }
}
