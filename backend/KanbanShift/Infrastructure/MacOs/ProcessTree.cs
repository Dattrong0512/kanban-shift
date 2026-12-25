using System.Text;

namespace KanbanShift.Infrastructure.MacOs;

/// <summary>
/// What a Job Object is on Windows (D9): a child, everything it starts, and one way to end them all. Every child leads a session of its own. A program
/// that leaves the session is found through its parent, and one whose parent ended through a mark in its environment.
/// </summary>
internal sealed class ProcessTree
{
    public const string MarkVariable = "KANBANSHIFT_JOB";
    private static int _count;

    private readonly Lock _lock = new();
    private readonly Dictionary<int, long> _leaders = [];
    private readonly byte[] _markBytes;

    public ProcessTree()
    {
        Mark = $"{ProcessGuard.Id}-{Interlocked.Increment(ref _count)}.";
        _markBytes = Encoding.ASCII.GetBytes($"{MarkVariable}={Mark}");
    }

    /// <summary>The value of <see cref="MarkVariable"/> for the children of this tree.</summary>
    public string Mark { get; }

    public void Add(int pid)
    {
        var process = MacProcess.Find(pid) ?? throw new InvalidOperationException("The process ended before KanbanShift could follow it.");
        lock (_lock)
        {
            _leaders[pid] = process.StartTicks;
        }

        ProcessGuard.Watch(pid);
    }

    public int[] ProcessIds()
    {
        Dictionary<int, long> leaders;
        lock (_lock)
        {
            leaders = new Dictionary<int, long>(_leaders);
        }

        if (leaders.Count == 0)
        {
            return [];
        }

        var all = MacProcess.OfUser();
        foreach (var process in all)
        {
            // Another program got the id of a leader that ended.
            if (leaders.TryGetValue(process.Pid, out var start) && start != process.StartTicks)
            {
                leaders.Remove(process.Pid);
            }
        }

        var oldest = leaders.Count == 0 ? long.MaxValue : leaders.Values.Min();
        var children = all.ToLookup(p => p.Parent);
        var found = new HashSet<int>();
        var open = new Queue<MacProcess>(all.Where(p => leaders.ContainsKey(p.Pid) || leaders.ContainsKey(p.Group) || leaders.ContainsKey(LibC.getsid(p.Pid))
            || (p.Parent == 1 && p.StartTicks >= oldest && MacProcess.HasInEnvironment(p.Pid, _markBytes))));
        while (open.TryDequeue(out var process))
        {
            if (process.Pid != Environment.ProcessId && found.Add(process.Pid))
            {
                foreach (var child in children[process.Pid])
                {
                    open.Enqueue(child);
                }
            }
        }

        return [.. found];
    }

    /// <summary>Repeats, because a program can start another one while it is being ended.</summary>
    public void Kill()
    {
        for (var round = 0; round < 20; round++)
        {
            var ids = ProcessIds();
            if (ids.Length == 0)
            {
                return;
            }

            foreach (var pid in ids)
            {
                _ = LibC.kill(pid, LibC.SIGKILL);
            }

            Thread.Sleep(5);
        }
    }

    public void Close()
    {
        Kill();
        lock (_lock)
        {
            foreach (var pid in _leaders.Keys)
            {
                ProcessGuard.Forget(pid);
            }

            _leaders.Clear();
        }
    }
}
