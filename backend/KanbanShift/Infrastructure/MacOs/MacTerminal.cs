using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Windows;
using Microsoft.Win32.SafeHandles;

namespace KanbanShift.Infrastructure.MacOs;

/// <summary>A pseudo terminal of macOS with a program in it (D33).</summary>
internal sealed class MacTerminal : IDisposable
{
    /// <summary>The first terminal that the leader of a session opens controls the session, so Ctrl+C and job control work. zsh would open it in another way.</summary>
    private const string Attach = "exec <\"$0\" >\"$0\" 2>&1; exec \"$@\"";

    private readonly SafeFileHandle _host;

    private MacTerminal(SafeFileHandle host, Process process)
    {
        _host = host;
        Process = process;
        Input = Duplicate(host);
        Output = Duplicate(host);
    }

    public Process Process { get; }

    public SafeFileHandle Input { get; }

    public SafeFileHandle Output { get; }

    /// <summary>The program does not run yet: resume it when it is followed.</summary>
    public static MacTerminal Start(ConPtySpec spec, IReadOnlyDictionary<string, string> environment, short columns, short rows)
    {
        var host = Owned(LibC.posix_openpt(LibC.O_RDWR | LibC.O_NOCTTY));
        try
        {
            var descriptor = (int)host.DangerousGetHandle();
            var name = new byte[128];
            if (LibC.grantpt(descriptor) != 0 || LibC.unlockpt(descriptor) != 0 || LibC.ptsname_r(descriptor, name, (nuint)name.Length) != 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            var device = Encoding.UTF8.GetString(name.AsSpan(0, name.AsSpan().IndexOf((byte)0)));
            using var program = Owned(LibC.open(device, LibC.O_RDWR | LibC.O_NOCTTY));
            Resize(host, columns, rows);
            var start = new ProcessStartInfo("/bin/bash")
            {
                WorkingDirectory = spec.WorkingDirectory,
                StandardInputHandle = program,
                StandardOutputHandle = program,
                StandardErrorHandle = program,
                StartDetached = true,
                InheritedHandles = [],
            };
            if (OperatingSystem.IsMacOS())
            {
                start.StartSuspended = true;
            }

            foreach (var argument in new[] { "--norc", "--noprofile", "-c", Attach, device, spec.FileName }.Concat(spec.Arguments))
            {
                start.ArgumentList.Add(argument);
            }

            start.Environment.Clear();
            foreach (var (key, value) in environment)
            {
                start.Environment[key] = value;
            }

            return new MacTerminal(host, Process.Start(start)!);
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    public void Resize(short columns, short rows)
    {
        if (!_host.IsClosed)
        {
            Resize(_host, columns, rows);
        }
    }

    public void Dispose()
    {
        _host.Dispose();
        Process.Dispose();
    }

    private static void Resize(SafeFileHandle host, short columns, short rows)
    {
        var size = new LibC.WindowSize
        {
            Rows = (ushort)rows,
            Columns = (ushort)columns,
        };
        if (LibC.SetWindowSize((int)host.DangerousGetHandle(), size) != 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    private static SafeFileHandle Duplicate(SafeFileHandle handle) => Owned(LibC.dup((int)handle.DangerousGetHandle()));

    private static SafeFileHandle Owned(int descriptor) =>
        descriptor >= 0 ? new SafeFileHandle(descriptor, ownsHandle: true) : throw new Win32Exception(Marshal.GetLastPInvokeError());
}
