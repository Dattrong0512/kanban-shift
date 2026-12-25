using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace KanbanShift.Tests;

/// <summary>What differs between Windows and macOS for the tests.</summary>
internal static class TestOs
{
    /// <summary>For <c>SkipUnless</c>: the test covers something only this system has.</summary>
    public static bool IsWindows => OperatingSystem.IsWindows();

    public static bool IsMac => OperatingSystem.IsMacOS();

    public static string Exe(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    public static string Shell => OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";

    /// <summary>The same full path on this system: <c>C:\Repo\a</c> is <c>/Repo/a</c> on macOS.</summary>
    public static string Rooted(string windowsPath) =>
        IsWindows || !windowsPath.StartsWith("C:", StringComparison.OrdinalIgnoreCase) ? windowsPath : windowsPath[2..].Replace('\\', '/');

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
