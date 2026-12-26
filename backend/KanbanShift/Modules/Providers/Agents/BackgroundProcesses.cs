using KanbanShift.Infrastructure.Processes;

namespace KanbanShift.Modules.Providers.Agents;

/// <summary>
/// D42: tells whether a CLI left a command running. The CLI does not say so itself, so more processes than it had before its first tool count
/// as a command. Asking costs little, so the fewest processes ever seen are the CLI alone.
/// </summary>
internal sealed class BackgroundProcesses(ManagedProcess process)
{
    private int _alone = int.MaxValue;

    public void Observe() => _ = Count();

    public bool Any()
    {
        var count = Count();
        return count > Volatile.Read(ref _alone);
    }

    private int Count()
    {
        int count;
        try
        {
            count = process.Process.HasExited ? 0 : process.Job.ProcessIds().Length;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return 0;
        }

        if (count > 0 && count < Volatile.Read(ref _alone))
        {
            Volatile.Write(ref _alone, count);
        }

        return count;
    }
}
