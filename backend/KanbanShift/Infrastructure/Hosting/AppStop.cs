using KanbanShift.Infrastructure.Terminals;
using KanbanShift.Infrastructure.Windows;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Infrastructure.Hosting;

/// <summary>A module tells what it does now that would end with this app. Terminals in the daemon go on, so they are not part of it.</summary>
public interface IBusyWork
{
    /// <returns>Short names for the user, such as "SHOP-21: Implement".</returns>
    Task<IReadOnlyList<string>> BusyAsync(CancellationToken ct);
}

/// <summary>Stops this app (D41). Terminal agents run in their own daemon, so whoever stops the app says what happens with them.</summary>
public sealed class AppStop(IHostApplicationLifetime lifetime, TerminalDaemon daemon, IEnumerable<IBusyWork> work, ILogger<AppStop> log)
{
    private int _asking;

    public async Task<IReadOnlyList<string>> BusyAsync(CancellationToken ct = default)
    {
        List<string> busy = [];
        foreach (var part in work)
        {
            busy.AddRange(await part.BusyAsync(ct).ConfigureAwait(false));
        }

        return busy;
    }

    public void Stop(bool keepTerminals)
    {
        log.LogInformation("Stopping. Terminal agents {Choice}.", keepTerminals ? "go on" : "stop too");
        daemon.EndWithApp = !keepTerminals;
        lifetime.StopApplication();
    }

    /// <summary>For the tray. Asks only when terminal agents run.</summary>
    /// <returns>False when the user changed their mind.</returns>
    public async Task<bool> AskAndStopAsync()
    {
        if (Interlocked.Exchange(ref _asking, 1) != 0)
        {
            return false;
        }

        try
        {
            var terminals = await CountTerminalsAsync().ConfigureAwait(false);
            var choice = terminals == 0 ? StopChoice.StopAll : StopDialog.Ask(terminals, await BusyAsync().ConfigureAwait(false));
            if (choice == StopChoice.Cancel)
            {
                return false;
            }

            Stop(keepTerminals: choice == StopChoice.KeepTerminals);
            return true;
        }
        finally
        {
            Volatile.Write(ref _asking, 0);
        }
    }

    private async Task<int> CountTerminalsAsync()
    {
        try
        {
            return (await daemon.ListAsync().ConfigureAwait(false)).Count(s => !s.Exited && s.Owner is null);
        }
        catch (Exception ex) when (ex is TerminalDaemonException or TimeoutException or IOException)
        {
            log.LogWarning("The terminal service did not say what runs: {Reason}", ex.Message);
            return 0;
        }
    }
}
