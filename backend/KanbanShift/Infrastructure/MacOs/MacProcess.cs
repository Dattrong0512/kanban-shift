using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace KanbanShift.Infrastructure.MacOs;

/// <param name="Pid">Its id.</param>
/// <param name="Parent">Its parent, or 1 when that one ended.</param>
/// <param name="Group">Its process group.</param>
/// <param name="StartTicks">When it started, as UTC ticks. Together with the id it never repeats.</param>
internal readonly record struct MacProcess(int Pid, int Parent, int Group, long StartTicks)
{
    private const int InfoSize = 136; // struct proc_bsdinfo
    private const int PathInfoSize = 2352; // struct proc_vnodepathinfo
    private const int WorkingDirectoryOffset = 152;

    /// <summary>A live process, or null. A process that ended and waits for its parent does not count.</summary>
    public static MacProcess? Find(int pid) => Read(pid, out _);

    /// <summary>The live processes of this user.</summary>
    public static List<MacProcess> OfUser()
    {
        var user = LibC.getuid();
        var ids = new int[LibC.proc_listpids(LibC.PROC_ALL_PIDS, 0, [], 0) / sizeof(int) + 64];
        var count = LibC.proc_listpids(LibC.PROC_ALL_PIDS, 0, ids, ids.Length * sizeof(int)) / sizeof(int);
        var found = new List<MacProcess>();
        foreach (var pid in ids.AsSpan(0, Math.Max(0, count)))
        {
            if (pid > 0 && Read(pid, out var owner) is { } process && owner == user)
            {
                found.Add(process);
            }
        }

        return found;
    }

    /// <summary>True when the process, or an ancestor that gave it its environment, started with this text in a variable. macOS hides it for its own programs.</summary>
    public static bool HasInEnvironment(int pid, ReadOnlySpan<byte> text)
    {
        ReadOnlySpan<int> name = [LibC.CTL_KERN, LibC.KERN_PROCARGS2, pid];
        nuint size = 0;
        if (LibC.sysctl(name, 3, [], ref size, 0, 0) != 0 || size == 0)
        {
            return false;
        }

        var buffer = new byte[size];
        return LibC.sysctl(name, 3, buffer, ref size, 0, 0) == 0 && buffer.AsSpan(0, (int)size).IndexOf(text) >= 0;
    }

    /// <summary>True when a program has this file open. macOS lets anyone open or delete it nevertheless.</summary>
    public static bool HasOpen(string file) => LibC.proc_listpidspath(LibC.PROC_ALL_PIDS, 0, file, 0, new int[64], 64 * sizeof(int)) > 0;

    /// <summary>True when another program of this user works in this folder, such as a shell or a development server.</summary>
    public static bool WorksIn(string folder)
    {
        var inside = folder.TrimEnd('/') + "/";
        var info = new byte[PathInfoSize];
        foreach (var process in OfUser())
        {
            if (process.Pid == Environment.ProcessId || LibC.proc_pidinfo(process.Pid, LibC.PROC_PIDVNODEPATHINFO, 0, info, PathInfoSize) != PathInfoSize)
            {
                continue;
            }

            var path = info.AsSpan(WorkingDirectoryOffset, 1024);
            var directory = Encoding.UTF8.GetString(path[..Math.Max(0, path.IndexOf((byte)0))]);
            if ((directory + "/").StartsWith(inside, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static MacProcess? Read(int pid, out int owner)
    {
        Span<byte> info = stackalloc byte[InfoSize];
        owner = -1;
        if (LibC.proc_pidinfo(pid, LibC.PROC_PIDTBSDINFO, 0, info, InfoSize) != InfoSize)
        {
            return null;
        }

        owner = MemoryMarshal.Read<int>(info[20..]);
        var seconds = BinaryPrimitives.ReadInt64LittleEndian(info[120..]);
        var microseconds = BinaryPrimitives.ReadInt64LittleEndian(info[128..]);
        return new MacProcess(pid, MemoryMarshal.Read<int>(info[16..]), MemoryMarshal.Read<int>(info[100..]),
            DateTime.UnixEpoch.Ticks + (seconds * TimeSpan.TicksPerSecond) + (microseconds * TimeSpan.TicksPerMicrosecond));
    }
}
