using System.ComponentModel;
using System.Runtime.InteropServices;
using KanbanShift.Infrastructure.MacOs;
using KanbanShift.Infrastructure.Windows;
using Microsoft.Win32.SafeHandles;

namespace KanbanShift.Infrastructure.Processes;

/// <summary>
/// Windows Job Object with KILL_ON_JOB_CLOSE (D9). Closing the handle kills every process in the job. On macOS a <see cref="ProcessTree"/> does the same.
/// </summary>
public sealed class JobObject : IDisposable
{
    private readonly ProcessTree? _tree;
    private nint _handle;

    public JobObject(bool allowBreakaway = false)
    {
        if (OperatingSystem.IsMacOS())
        {
            _tree = new ProcessTree();
            return;
        }

        _handle = Kernel32.CreateJobObjectW(0, null);
        if (_handle == 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        var limitFlags = Kernel32.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (allowBreakaway)
        {
            limitFlags |= Kernel32.JOB_OBJECT_LIMIT_BREAKAWAY_OK;
        }

        var info = new Kernel32.JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new()
            {
                LimitFlags = limitFlags,
            },
        };
        var size = Marshal.SizeOf<Kernel32.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!Kernel32.SetInformationJobObject(_handle, Kernel32.JobObjectExtendedLimitInformation, ptr, (uint)size))
            {
                var err = Marshal.GetLastPInvokeError();
                Kernel32.CloseHandle(_handle);
                _handle = 0;
                throw new Win32Exception(err);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    /// <summary>For the environment of a child on macOS, or null.</summary>
    internal string? Mark => _tree?.Mark;

    public void Assign(SafeProcessHandle process)
    {
        if (_tree is not null)
        {
            _tree.Add(process.ProcessId);
            return;
        }

        ObjectDisposedException.ThrowIf(_handle == 0, this);
        if (!Kernel32.AssignProcessToJobObject(_handle, process.DangerousGetHandle()))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    /// <summary>Put the current process in this job: every child and grandchild inherits it (app-level job).</summary>
    public void AssignCurrentProcess()
    {
        if (_tree is not null)
        {
            // The guard watches every tree on its own.
            return;
        }

        if (!Kernel32.AssignProcessToJobObject(_handle, Kernel32.GetCurrentProcess()))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    public bool Contains(int pid)
    {
        if (_tree is not null)
        {
            return _tree.ProcessIds().Contains(pid);
        }

        using var h = ProcessInfo.Open(pid);
        return h is not null && Kernel32.IsProcessInJob(h.DangerousGetHandle(), _handle, out var inJob) && inJob;
    }

    public int[] ProcessIds()
    {
        if (_tree is not null)
        {
            return _tree.ProcessIds();
        }

        const int max = 4096;
        var size = 8 + (max * nint.Size);
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (!Kernel32.QueryInformationJobObject(_handle, Kernel32.JobObjectBasicProcessIdList, buf, (uint)size, out _))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            var count = Marshal.ReadInt32(buf, 4);
            var ids = new int[count];
            for (var i = 0; i < count; i++)
            {
                ids[i] = (int)Marshal.ReadIntPtr(buf, 8 + (i * nint.Size));
            }

            return ids;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    public void Terminate(uint exitCode = 1)
    {
        _tree?.Kill();
        if (_handle != 0)
        {
            Kernel32.TerminateJobObject(_handle, exitCode);
        }
    }

    public void Dispose()
    {
        _tree?.Close();
        if (_handle != 0)
        {
            Kernel32.CloseHandle(_handle);
            _handle = 0;
        }
    }
}

public static class ProcessInfo
{
    internal static SafeProcessHandle? Open(int pid)
    {
        var h = Kernel32.OpenProcess(Kernel32.PROCESS_QUERY_LIMITED_INFORMATION | Kernel32.SYNCHRONIZE, false, (uint)pid);
        return h == 0 ? null : new SafeProcessHandle(h, ownsHandle: true);
    }

    /// <summary>Exact creation time (FILETIME, UTC ticks) of a LIVE process via an already-open handle (no PID-reuse race), or null when exited.</summary>
    public static long? CreationTimeUtcTicks(SafeProcessHandle handle)
    {
        if (handle.IsInvalid || handle.IsClosed)
        {
            return null;
        }

        if (OperatingSystem.IsMacOS())
        {
            return CreationTimeUtcTicks(handle.ProcessId);
        }

        var addedRef = false;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            var raw = handle.DangerousGetHandle();
            if (!Kernel32.GetProcessTimes(raw, out var creation, out _, out _, out _))
            {
                return null;
            }

            if (Kernel32.GetExitCodeProcess(raw, out var code) && code != Kernel32.STILL_ACTIVE)
            {
                return null;
            }

            return DateTime.FromFileTimeUtc(creation).Ticks;
        }
        finally
        {
            if (addedRef)
            {
                handle.DangerousRelease();
            }
        }
    }

    /// <summary>Exact creation time (FILETIME, UTC ticks) of a LIVE process, or null when it is gone.</summary>
    public static long? CreationTimeUtcTicks(int pid)
    {
        if (OperatingSystem.IsMacOS())
        {
            return MacProcess.Find(pid)?.StartTicks;
        }

        using var h = Open(pid);
        return h is null ? null : CreationTimeUtcTicks(h);
    }

    public static bool IsAlive(int pid) => CreationTimeUtcTicks(pid) is not null;
}
