using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using KanbanShift.Infrastructure.MacOs;
using KanbanShift.Infrastructure.Hosting;

namespace KanbanShift.Infrastructure.Windows;

internal static class DesktopShortcut
{
    internal const string FileName = "KanbanShift.lnk";
    private const string Description = "Open KanbanShift";

    /// <returns>The path of the shortcut when it was created or now points to this program; otherwise null.</returns>
    public static string? EnsureForCurrentUser()
    {
        if (!Environment.UserInteractive
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("KANBANSHIFT_HOME"))
            || Environment.ProcessPath is not { } executable
            || !string.Equals(Path.GetFileName(executable), AppInfo.ExecutableName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!OperatingSystem.IsWindows())
        {
            return EnsureOnMac(executable);
        }

        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        try
        {
            return Ensure(desktop, executable) ? Path.Combine(desktop, FileName) : null;
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("KanbanShift could not create its desktop shortcut.");
            return null;
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static string? EnsureOnMac(string executable)
    {
        var applications = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications");
        try
        {
            return AppBundle.Ensure(applications, executable) ? Path.Combine(applications, AppBundle.Name) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("KanbanShift could not create its app in ~/Applications.");
            return null;
        }
    }

    /// <returns>True when the shortcut was written.</returns>
    [SupportedOSPlatform("windows")]
    internal static bool Ensure(string desktop, string executable)
    {
        if (!Directory.Exists(desktop) || !File.Exists(executable))
        {
            return false;
        }

        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null || Activator.CreateInstance(shellType) is not { } shell)
        {
            return false;
        }

        try
        {
            var path = Path.Combine(desktop, FileName);
            var exists = File.Exists(path);
            dynamic shortcut = ((dynamic)shell).CreateShortcut(path);
            try
            {
                if (exists && (!string.Equals((string)shortcut.Description, Description, StringComparison.Ordinal)
                    || !string.IsNullOrEmpty((string)shortcut.Arguments)
                    || string.Equals((string)shortcut.TargetPath, executable, StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }

                shortcut.Description = Description;
                shortcut.TargetPath = executable;
                shortcut.WorkingDirectory = Path.GetDirectoryName(executable);
                shortcut.WindowStyle = 7;
                shortcut.Save();
                return true;
            }
            finally
            {
                Marshal.FinalReleaseComObject((object)shortcut);
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject(shell);
        }
    }
}
