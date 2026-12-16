using KanbanShift.Infrastructure.Processes;

namespace KanbanShift.Modules.Providers.Agents;

/// <summary>
/// Coordinates concurrent <see cref="KillAsync"/> and <see cref="DisposeAsync"/> calls on a per-turn
/// <see cref="ManagedProcess"/> so interrupting or disposing an agent can never race with turn cleanup.
/// </summary>
internal sealed class TurnProcess(ManagedProcess process) : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private int _activeKills;
    private bool _disposed;
    private TaskCompletionSource? _killsDrained;

    public ManagedProcess Managed => process;

    public async Task KillAsync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _activeKills++;
        }

        try
        {
            await process.KillAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or IOException)
        {
            // Already exited or disposed.
        }
        finally
        {
            TaskCompletionSource? drained = null;
            lock (_gate)
            {
                _activeKills--;
                if (_activeKills == 0 && _disposed)
                {
                    drained = _killsDrained;
                }
            }

            drained?.TrySetResult();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? waitForKills = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_activeKills > 0)
            {
                _killsDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waitForKills = _killsDrained.Task;
            }
        }

        if (waitForKills is not null)
        {
            await waitForKills.ConfigureAwait(false);
        }

        try
        {
            await process.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or IOException)
        {
            // Already disposed.
        }
    }
}
