using KanbanShift.Infrastructure.Processes;

namespace KanbanShift.Modules.Providers.Agents;

/// <summary>
/// D42: tells whether a CLI left a command running. The CLI does not say so itself, so more processes than it had before its first tool count
/// as a command. A CLI starts as a few processes one after the other, so only a count from after it answered is the CLI alone.
/// </summary>
internal sealed class BackgroundProcesses(Func<int> running)
{
    private readonly Lock _lock = new();
    private int? _alone;
    private bool _toolSeen;

    public static BackgroundProcesses Of(ManagedProcess process) => new(() =>
    {
        try
        {
            return process.Process.HasExited ? 0 : process.Job.ProcessIds().Length;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return 0;
        }
    });

    /// <summary>The CLI answered. Until its first tool, everything that runs belongs to it.</summary>
    public void Answered() => Count(tool: false);

    /// <summary>A tool starts, and its command may run already.</summary>
    public void ToolStarts() => Count(tool: true);

    public bool Any()
    {
        lock (_lock)
        {
            var count = running();
            if (count > 0 && count < _alone)
            {
                _alone = count;
            }

            return count > _alone;
        }
    }

    private void Count(bool tool)
    {
        lock (_lock)
        {
            var count = running();
            if (count > 0 && (_alone is null || count < _alone || (!tool && !_toolSeen)))
            {
                _alone = count;
            }

            _toolSeen |= tool;
        }
    }
}
