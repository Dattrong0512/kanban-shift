using System.Runtime.InteropServices;

namespace KanbanShift.Infrastructure.MacOs;

/// <summary>System calls of macOS that .NET does not offer. Callers wrap them.</summary>
internal static partial class LibC
{
    public const int SIGKILL = 9;
    public const int SIGTERM = 15;
    public const int O_RDWR = 0x2;
    public const int O_NOCTTY = 0x20000;
    public const int PROC_ALL_PIDS = 1;
    public const int PROC_PIDTBSDINFO = 3;
    public const int PROC_PIDVNODEPATHINFO = 9;
    public const int CTL_KERN = 1;
    public const int KERN_PROCARGS2 = 49;
    public const int CS_DARWIN_USER_CACHE_DIR = 65538;
    private const nuint TIOCSWINSZ = 0x80087467;

    [StructLayout(LayoutKind.Sequential)]
    public struct WindowSize
    {
        public ushort Rows, Columns, PixelWidth, PixelHeight;
    }

    [LibraryImport("libc", SetLastError = true)]
    public static partial int kill(int pid, int signal);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int getsid(int pid);

    [LibraryImport("libc")]
    public static partial int getuid();

    [LibraryImport("libc")]
    public static partial nuint confstr(int name, Span<byte> buffer, nuint size);

    [LibraryImport("libc")]
    public static partial int isatty(int descriptor);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int sysctl(ReadOnlySpan<int> name, uint nameLength, Span<byte> value, ref nuint valueLength, nint newValue, nuint newLength);

    [LibraryImport("libproc", SetLastError = true)]
    public static partial int proc_listpids(uint type, uint typeInfo, Span<int> buffer, int size);

    [LibraryImport("libproc", SetLastError = true)]
    public static partial int proc_pidinfo(int pid, int flavor, ulong argument, Span<byte> buffer, int size);

    [LibraryImport("libproc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int proc_listpidspath(uint type, uint typeInfo, string path, uint pathFlags, Span<int> buffer, int size);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int posix_openpt(int flags);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int grantpt(int descriptor);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int unlockpt(int descriptor);

    [LibraryImport("libc")]
    public static partial int ptsname_r(int descriptor, Span<byte> buffer, nuint size);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int open(string path, int flags);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int dup(int descriptor);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ioctl(int descriptor, nuint request, in WindowSize size);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int ioctlOnStack(int descriptor, nuint request, nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, in WindowSize size);

    /// <summary>Apple silicon passes the variable arguments of a C function on the stack, so the registers before them are filled up.</summary>
    public static int SetWindowSize(int descriptor, WindowSize size) =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? ioctlOnStack(descriptor, TIOCSWINSZ, 0, 0, 0, 0, 0, 0, size)
            : ioctl(descriptor, TIOCSWINSZ, size);
}
