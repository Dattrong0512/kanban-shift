using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PoC.Process;

/// <summary>Windows Job Object with KILL_ON_JOB_CLOSE plus the queries the PoC needs.</summary>
internal sealed partial class JobObject : IDisposable
{
    private nint _handle;
    public string Name { get; }

    public JobObject(string name)
    {
        Name = name;
        _handle = CreateJobObjectW(0, null);
        if (_handle == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE },
        };
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(_handle, 9 /* ExtendedLimitInformation */, ptr, (uint)size))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    public void Assign(SafeProcessHandle process)
    {
        if (!AssignProcessToJobObject(_handle, process.DangerousGetHandle()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public void AssignCurrentProcess()
    {
        if (!AssignProcessToJobObject(_handle, GetCurrentProcess())) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public bool Contains(int pid)
    {
        using var h = OpenProcessHandle(pid);
        if (h is null) return false;
        return IsProcessInJob(h.DangerousGetHandle(), _handle, out var result) && result;
    }

    public int[] ProcessIds()
    {
        const int max = 1024;
        var size = 8 + max * nint.Size;
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryInformationJobObject(_handle, 3 /* BasicProcessIdList */, buf, (uint)size, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var count = Marshal.ReadInt32(buf, 4);
            var ids = new int[count];
            for (var i = 0; i < count; i++) ids[i] = (int)Marshal.ReadIntPtr(buf, 8 + i * nint.Size);
            return ids;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public void Terminate(uint exitCode = 1) { if (_handle != 0) TerminateJobObject(_handle, exitCode); }

    public void Dispose() { if (_handle != 0) { CloseHandle(_handle); _handle = 0; } }

    /// <summary>Is the given process in ANY job? (null job handle)</summary>
    public static bool InAnyJob(int pid)
    {
        using var h = OpenProcessHandle(pid);
        return h is not null && IsProcessInJob(h.DangerousGetHandle(), 0, out var r) && r;
    }

    internal static SafeProcessHandle? OpenProcessHandle(int pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, false, (uint)pid);
        return h == 0 ? null : new SafeProcessHandle(h, ownsHandle: true);
    }

    /// <summary>Exact creation time (FILETIME UTC ticks) or null when the process is gone.</summary>
    public static long? CreationTimeUtcTicks(int pid)
    {
        using var h = OpenProcessHandle(pid);
        if (h is null) return null;
        if (!GetProcessTimes(h.DangerousGetHandle(), out var c, out var exit, out _, out _)) return null;
        // A process that has exited but whose object is still referenced reports a non-zero exit time.
        if (GetExitCodeProcess(h.DangerousGetHandle(), out var code) && code != STILL_ACTIVE) return null;
        return DateTime.FromFileTimeUtc(c).Ticks;
    }

    public static bool IsAlive(int pid) => CreationTimeUtcTicks(pid) is not null;

    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, SYNCHRONIZE = 0x100000;
    private const uint STILL_ACTIVE = 259;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS { public ulong a, b, c, d, e, f; }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateJobObjectW(nint attrs, string? name);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(nint job, int cls, nint info, uint len);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryInformationJobObject(nint job, int cls, nint info, uint len, out uint ret);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint job, nint process);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(nint job, uint exitCode);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsProcessInJob(nint process, nint job, [MarshalAs(UnmanagedType.Bool)] out bool result);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint h);
    [LibraryImport("kernel32.dll")] private static partial nint GetCurrentProcess();
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(nint h, out long creation, out long exit, out long kernel, out long user);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(nint h, out uint code);
}
