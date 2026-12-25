using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace KanbanShift.Tests;

/// <summary>What differs between Windows and macOS for the tests.</summary>
internal static partial class TestOs
{
    /// <summary>For <c>SkipUnless</c>: the test covers something only this system has.</summary>
    public static bool IsWindows => OperatingSystem.IsWindows();

    public static bool IsMac => OperatingSystem.IsMacOS();

    public static string Exe(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    public static string Shell => OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";

    /// <summary>The same full path on this system: <c>C:\Repo\a</c> is <c>/Repo/a</c> on macOS.</summary>
    public static string Rooted(string windowsPath)
    {
        if (IsWindows)
        {
            return windowsPath;
        }

        var path = windowsPath.StartsWith("C:", StringComparison.OrdinalIgnoreCase) ? windowsPath[2..] : windowsPath;
        return path.Replace('\\', '/');
    }

    /// <summary>Until it is disposed, nothing can delete or move the file: it is open on Windows, and locked as in Finder on macOS.</summary>
    public static IDisposable Hold(string file) =>
        IsWindows ? new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read) : new FinderLock(file);

    private sealed class FinderLock : IDisposable
    {
        private readonly string _file;

        public FinderLock(string file)
        {
            _file = file;
            Set("uchg");
        }

        public void Dispose() => Set("nouchg");

        private void Set(string flag)
        {
            using var process = Process.Start("/usr/bin/chflags", [flag, _file]);
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
    }

    /// <summary>The same command for the shell of this system, for the few forms of cmd.exe that the tests use.</summary>
    public static string Command(string windows)
    {
        if (IsWindows)
        {
            return windows;
        }

        var command = IfElse().Replace(windows, m => $"if [ -e {m.Groups[1].Value.Replace('\\', '/')} ]; then {m.Groups[2].Value}; else {m.Groups[3].Value}; fi");
        command = IfMissing().Replace(command, m => $"if [ ! -e {m.Groups[1].Value.Replace('\\', '/')} ]; then {m.Groups[2].Value}; fi");
        command = Wait().Replace(command, "sleep $1");
        command = command.Replace("exit /b", "exit", StringComparison.Ordinal).Replace(" & ", "; ", StringComparison.Ordinal);
        return Variable().Replace(command, "$$$1");
    }

    [GeneratedRegex(@"if exist (\S+) \((.*?)\) else \((.*?)\)")]
    private static partial Regex IfElse();

    [GeneratedRegex(@"if not exist (\S+) ([^&]*[^& ])")]
    private static partial Regex IfMissing();

    [GeneratedRegex(@"%(\w+)%")]
    private static partial Regex Variable();

    [GeneratedRegex(@"ping -n (\d+) 127\.0\.0\.1 >nul")]
    private static partial Regex Wait();

    /// <summary>Arguments of <see cref="Shell"/> for one command.</summary>
    public static string[] ShellArguments(string command) => OperatingSystem.IsWindows() ? ["/c", command] : ["-c", command];

    /// <summary>A command that starts a second process and waits a minute.</summary>
    public static string WaitInChild => OperatingSystem.IsWindows() ? "ping -n 60 127.0.0.1 > nul" : "sleep 60; true";

    public static Process StartShell(string command) =>
        Process.Start(new ProcessStartInfo(Shell, ShellArguments(command))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;

    /// <summary>A directory junction, or a symbolic link on macOS.</summary>
    public static void LinkFolder(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        using var process = Process.Start(new ProcessStartInfo(Shell, $"/d /s /c \"mklink /J \"{link}\" \"{target}\" >nul\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        Assert.True(process.WaitForExit(10_000));
        Assert.Equal(0, process.ExitCode);
    }

    /// <summary>A script that <see cref="Shell"/> runs, with the extension it needs.</summary>
    public static string WriteScript(string folder, string name, string windows, string mac)
    {
        var path = Path.Combine(folder, name + (OperatingSystem.IsWindows() ? ".cmd" : ".sh"));
        File.WriteAllText(path, OperatingSystem.IsWindows() ? windows : "#!/bin/sh\n" + mac);
        MakeExecutable(path);
        return path;
    }

    public static void MakeExecutable(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>The temporary folder of macOS is behind a link, and Git reports paths without links.</summary>
    [ModuleInitializer]
    internal static void ResolveTemporaryFolder()
    {
        if (OperatingSystem.IsMacOS() && Path.GetTempPath() is { } folder && folder.StartsWith("/var/", StringComparison.Ordinal))
        {
            Environment.SetEnvironmentVariable("TMPDIR", "/private" + folder);
        }
    }
}
