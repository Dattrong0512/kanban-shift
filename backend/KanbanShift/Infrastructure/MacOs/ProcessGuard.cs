using System.Diagnostics;

namespace KanbanShift.Infrastructure.MacOs;

/// <summary>
/// Ends the children when KanbanShift itself is killed (D9), which macOS does not do. A small shell reads the groups to watch from a pipe. The pipe
/// closes together with KanbanShift, whatever the reason.
/// </summary>
internal static class ProcessGuard
{
    private const string Script =
        """
        trap '' INT HUP TERM
        groups=" "
        while read -r action id; do
            case "$action" in
                +) groups="$groups$id " ;;
                -) groups="${groups/ $id / }" ;;
            esac
        done
        for id in $groups; do kill -KILL -- "-$id" 2>/dev/null; done
        marked=$(/bin/ps -axEww -o pid=,command= | /usr/bin/awk -v "mark=$1" 'index($0, mark) { print $1 }')
        for id in $marked; do kill -KILL "$id" 2>/dev/null; done
        """;

    private static readonly Lock WriteLock = new();
    private static readonly Lazy<StreamWriter> Pipe = new(Start);

    /// <summary>Marks the children of this process.</summary>
    public static string Id { get; } = Guid.NewGuid().ToString("N");

    public static void Watch(int group) => Send($"+ {group}");

    public static void Forget(int group) => Send($"- {group}");

    private static void Send(string line)
    {
        lock (WriteLock)
        {
            Pipe.Value.Write(line + "\n");
        }
    }

    private static StreamWriter Start()
    {
        var start = new ProcessStartInfo("/bin/bash")
        {
            RedirectStandardInput = true,
            StartDetached = true,
            InheritedHandles = [],
        };
        foreach (var argument in new[] { "-c", Script, "kanban-shift-guard", $"{ProcessTree.MarkVariable}={Id}-" })
        {
            start.ArgumentList.Add(argument);
        }

        var input = Process.Start(start)!.StandardInput;
        input.AutoFlush = true;
        return input;
    }
}
