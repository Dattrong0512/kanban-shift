#:property AllowUnsafeBlocks=true
#:property PublishAot=false
#:property NoWarn=CA1416
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

static void T(string name, Func<object?> f)
{
    try { Console.WriteLine($"[{name}] {f()}"); }
    catch (Exception e) { Console.WriteLine($"[{name}] THROW {e.GetType().Name}: {e.Message}"); }
}
static string Ps(string args)
{
    using var p = Process.Start(new ProcessStartInfo("/bin/ps", args) { RedirectStandardOutput = true })!;
    return p.StandardOutput.ReadToEnd().Trim();
}
static Process Start(Action<ProcessStartInfo> set, string script)
{
    var psi = new ProcessStartInfo("/bin/sh") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
    psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(script);
    set(psi);
    return Process.Start(psi)!;
}
var me = Environment.ProcessId;
T("os", () => RuntimeInformation.OSDescription + " " + RuntimeInformation.RuntimeIdentifier + " interactive=" + Environment.UserInteractive);
T("self", () => Ps($"-o pid,ppid,pgid,sess,tty,comm -p {me}"));
T("suspended", () =>
{
    using var p = Start(i => { i.StartSuspended = true; i.InheritedHandles = []; }, "echo hi; sleep 1");
    var before = Ps($"-o pid,ppid,pgid,stat,command -p {p.Id}");
    var spg = N.setpgid(p.Id, p.Id); var e = Marshal.GetLastPInvokeError();
    p.SafeHandle.Resume();
    var o = p.StandardOutput.ReadLine(); p.WaitForExit();
    return $"{before} | setpgid={spg} errno={e} | out={o} exit={p.ExitCode}";
});
T("newgroup", () => { using var p = Start(i => i.CreateNewProcessGroup = true, "sleep 1"); return Ps($"-o pid,ppid,pgid,sess,stat -p {p.Id}"); });
T("killOnParentExit", () => { using var p = Start(i => i.KillOnParentExit = true, "sleep 1"); return p.Id; });
T("detached", () => { using var p = Start(i => i.StartDetached = true, "echo out; sleep 1"); return p.StandardOutput.ReadLine() + " " + Ps($"-o pid,ppid,pgid,sess,stat -p {p.Id}"); });
T("detached+suspended+handles", () => { using var p = Start(i => { i.StartDetached = true; i.StartSuspended = true; i.InheritedHandles = []; }, "echo out; ls /dev/fd | tr '\\n' ' '; sleep 1"); var b = Ps($"-o pid,ppid,pgid,sess,stat -p {p.Id}"); p.SafeHandle.Resume(); return b + " " + p.StandardOutput.ReadLine() + " fds " + p.StandardOutput.ReadToEnd() + " exit=" + (p.WaitForExit(3000) ? p.ExitCode : -999); });
T("rawargs", () => { var psi = new ProcessStartInfo("/bin/sh", "-c \"echo 'a b' \\\"$HOME\\\"\"") { RedirectStandardOutput = true }; using var p = Process.Start(psi)!; return p.StandardOutput.ReadToEnd(); });
T("env-visible", () =>
{
    using var a = Start(i => i.Environment["KS_MARK"] = "one", "sleep 2; :");
    using var n = Process.Start(new ProcessStartInfo("node", "-e \"setTimeout(()=>{},2000)\"") { Environment = { ["KS_MARK"] = "two" } })!;
    Thread.Sleep(500);
    return "sh: " + Ps($"-E -ww -o command= -p {a.Id}").Contains("KS_MARK") + " node: " + Ps($"-E -ww -o command= -p {n.Id}").Contains("KS_MARK") + " sleep child: " + Ps("-axEww -o command=").Split('\n').Count(l => l.Contains("KS_MARK"));
});
T("starttime", () => { var b = new byte[136]; var n = N.proc_pidinfo(me, 3, 0, b, 136); return n + " ppid=" + BitConverter.ToInt32(b, 16) + " pgid=" + BitConverter.ToInt32(b, 100) + " start=" + BitConverter.ToInt64(b, 120) + "." + BitConverter.ToInt64(b, 128) + " net=" + new DateTimeOffset(Process.GetCurrentProcess().StartTime).ToUnixTimeMilliseconds(); });
T("pty", () =>
{
    var m = N.posix_openpt(2 | 0x20000); if (m < 0) return "openpt " + Marshal.GetLastPInvokeError();
    N.grantpt(m); N.unlockpt(m);
    var nb = new byte[128]; var r = N.ptsname_r(m, nb, 128); var name = Encoding.UTF8.GetString(nb).TrimEnd('\0');
    N.posix_spawnattr_init(out var attr); N.posix_spawnattr_setflags(ref attr, 0x400 | 0x4000 | 0x80);
    N.posix_spawn_file_actions_init(out var fa);
    N.posix_spawn_file_actions_addopen(ref fa, 0, "/dev/null", 0, 0);
    N.posix_spawn_file_actions_addopen(ref fa, 1, "/dev/null", 1, 0);
    N.posix_spawn_file_actions_addopen(ref fa, 2, "/dev/null", 1, 0);
    string?[] argv = ["/bin/sh", "-c", "exec <\"$KS_TTY\" >\"$KS_TTY\" 2>&1; unset KS_TTY; cd \"$1\" || exit 126; shift; exec \"$@\"", "sh", "/tmp", "/bin/sh", "-c", "tty; stty size; ps -o pid,pgid,sess,tty,tpgid -p $$; ls /dev/fd; read x; echo got $x; read y; stty size; exit 7", null];
    string?[] env = ["PATH=/usr/bin:/bin", "TERM=xterm-256color", "KS_TTY=" + name, null];
    var ws = new ushort[] { 30, 100, 0, 0 };
    var i1 = N.ioctl(m, 0x80087467, ws);
    var i1e = Marshal.GetLastPInvokeError();
    var rc = N.posix_spawn(out var pid, "/bin/sh", ref fa, ref attr, argv, env);
    if (rc != 0) return "spawn " + rc;
    var sb = new StringBuilder();
    sb.Append($"{name} ioctl={i1}/{i1e} pid={pid} " + Ps($"-o pid,pgid,sess,stat,tty -p {pid}"));
    N.kill(pid, 19);
    var fs = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(m, true), FileAccess.ReadWrite, 0, false);
    var t = Task.Run(() => { var b = new byte[4096]; try { while (true) { var k = fs.Read(b); if (k <= 0) { lock (sb) sb.Append("<EOF>"); break; } lock (sb) sb.Append(Encoding.UTF8.GetString(b, 0, k)); } } catch (Exception e) { lock (sb) sb.Append("<" + e.Message + ">"); } });
    Thread.Sleep(1500);
    fs.Write("hello\n"u8); Thread.Sleep(300);
    N.kill(pid, 0);
    ws[0] = 40; ws[1] = 140; sb.Append(" resize=" + N.ioctl(m, 0x80087467, ws)); fs.Write("z\n"u8);
    var w = N.waitpid(pid, out var st, 0);
    t.Wait(2000);
    return sb + $" wait={w} code={(st >> 8) & 255}";
});
T("mutex", () => { using var x = new Mutex(false, @"Local\KS-probe"); return x.WaitOne(0); });
T("pipe", () => { using var s = new System.IO.Pipes.NamedPipeServerStream("KanbanShift-0123456789abcdef", System.IO.Pipes.PipeDirection.InOut, 1, System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.CurrentUserOnly | System.IO.Pipes.PipeOptions.Asynchronous); return Path.GetTempPath(); });
T("folders", () => string.Join(" | ", new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.ProgramFiles }.Select(f => f + "=" + Environment.GetFolderPath(f))));
T("keychain", () => { Process.Start("/usr/bin/security", "default-keychain")!.WaitForExit(); Process.Start("/usr/bin/security", "show-keychain-info")!.WaitForExit(); return ""; });
T("tools", () => { Process.Start("/bin/sh", "-c \"which git gh node pwsh claude codex; ls -d /Applications/*.app | head -40; launchctl managername; echo SHELL=$SHELL; sw_vers\"")!.WaitForExit(); return ""; });

static partial class N
{
    [LibraryImport("libc", SetLastError = true)] internal static partial int setpgid(int pid, int pgid);
    [LibraryImport("libc", SetLastError = true)] internal static partial int kill(int pid, int sig);
    [LibraryImport("libc", SetLastError = true)] internal static partial int waitpid(int pid, out int status, int options);
    [LibraryImport("libproc")] internal static partial int proc_pidinfo(int pid, int flavor, ulong arg, byte[] buffer, int size);
    [LibraryImport("libc", SetLastError = true)] internal static partial int posix_openpt(int flags);
    [LibraryImport("libc", SetLastError = true)] internal static partial int grantpt(int fd);
    [LibraryImport("libc", SetLastError = true)] internal static partial int unlockpt(int fd);
    [LibraryImport("libc", SetLastError = true)] internal static partial int ptsname_r(int fd, byte[] buffer, nuint size);
    [DllImport("libc", SetLastError = true)] static extern int ioctl(int fd, nuint request, nint a, nint b, nint c, nint d, nint e, nint f, ushort[] size);
    [DllImport("libc", SetLastError = true, EntryPoint = "ioctl")] static extern int ioctlPlain(int fd, nuint request, ushort[] size);
    // arm64 macOS passes variadic arguments on the stack: fill x2-x7 first.
    internal static int ioctl(int fd, nuint request, ushort[] size) => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? ioctl(fd, request, 0, 0, 0, 0, 0, 0, size) : ioctlPlain(fd, request, size);
    [LibraryImport("libc")] internal static partial int posix_spawnattr_init(out nint attr);
    [LibraryImport("libc")] internal static partial int posix_spawnattr_setflags(ref nint attr, short flags);
    [LibraryImport("libc")] internal static partial int posix_spawn_file_actions_init(out nint fa);
    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)] internal static partial int posix_spawn_file_actions_addopen(ref nint fa, int fd, string path, int flags, ushort mode);
    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)] internal static partial int posix_spawn(out int pid, string path, ref nint fa, ref nint attr, string?[] argv, string?[] env);
}
