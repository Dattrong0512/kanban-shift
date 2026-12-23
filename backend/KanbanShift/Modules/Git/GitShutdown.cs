using Microsoft.Extensions.Hosting;

namespace KanbanShift.Modules.Git;

/// <summary>Lets Git commands that change a repository finish before the host exits, within the shutdown timeout of the host.</summary>
internal sealed class GitShutdown : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await GitRunner.WritesFinishedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Out of time. The app-level job ends what is left (D9).
        }
    }
}
