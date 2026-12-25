using System.Runtime.InteropServices;
using KanbanShift.Infrastructure.Windows;

namespace KanbanShift.Tests;

public sealed class DesktopShortcutTests
{
    [Fact(Skip = "Windows only", SkipUnless = nameof(TestOs.IsWindows), SkipType = typeof(TestOs))]
    public void Creates_an_app_shortcut_and_updates_its_target()
    {
        using var desktop = new TempDir();
        using var installation = new TempDir();
        var original = Path.Combine(installation.Path, "original.exe");
        var updated = Path.Combine(installation.Path, "updated.exe");
        File.WriteAllBytes(original, []);
        File.WriteAllBytes(updated, []);

        Assert.True(DesktopShortcut.Ensure(desktop.Path, original));
        Assert.False(DesktopShortcut.Ensure(desktop.Path, original));
        var link = Path.Combine(desktop.Path, DesktopShortcut.FileName);
        ReadShortcut(link, shortcut =>
        {
            Assert.Equal(original, (string)shortcut.TargetPath);
            Assert.Equal(installation.Path, (string)shortcut.WorkingDirectory);
            Assert.Empty((string)shortcut.Arguments);
        });

        Assert.True(DesktopShortcut.Ensure(desktop.Path, updated));
        ReadShortcut(link, shortcut => Assert.Equal(updated, (string)shortcut.TargetPath));
    }

    [Fact(Skip = "Windows only", SkipUnless = nameof(TestOs.IsWindows), SkipType = typeof(TestOs))]
    public void Preserves_custom_shortcuts_with_the_same_name()
    {
        using var desktop = new TempDir();
        using var installation = new TempDir();
        var original = Path.Combine(installation.Path, "original.exe");
        var updated = Path.Combine(installation.Path, "updated.exe");
        File.WriteAllBytes(original, []);
        File.WriteAllBytes(updated, []);

        var link = Path.Combine(desktop.Path, DesktopShortcut.FileName);
        ReadShortcut(link, shortcut =>
        {
            shortcut.TargetPath = original;
            shortcut.Description = "My shortcut";
            shortcut.Save();
        });
        var before = File.ReadAllBytes(link);

        Assert.False(DesktopShortcut.Ensure(desktop.Path, updated));

        Assert.Equal(before, File.ReadAllBytes(link));
    }

    private static void ReadShortcut(string path, Action<dynamic> inspect)
    {
        var shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!)!;
        try
        {
            object shortcut = ((dynamic)shell).CreateShortcut(path);
            try
            {
                inspect(shortcut);
            }
            finally
            {
                Marshal.FinalReleaseComObject(shortcut);
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject(shell);
        }
    }
}
