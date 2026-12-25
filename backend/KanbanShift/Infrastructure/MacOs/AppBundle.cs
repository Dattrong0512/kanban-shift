using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Security;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Windows;

namespace KanbanShift.Infrastructure.MacOs;

/// <summary>A small app in <c>~/Applications</c> that starts the installed program, so Spotlight and Launchpad find KanbanShift.</summary>
internal static class AppBundle
{
    public const string Name = "KanbanShift.app";

    /// <returns>True when the app was written.</returns>
    [UnsupportedOSPlatform("windows")]
    public static bool Ensure(string applications, string executable)
    {
        var contents = Path.Combine(applications, Name, "Contents");
        var launcher = Path.Combine(contents, "MacOS", "KanbanShift");
        var script = $"#!/bin/sh\nexec '{executable.Replace("'", "'\\''", StringComparison.Ordinal)}' \"$@\"\n";
        if (File.Exists(launcher) && File.ReadAllText(launcher) == script)
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(launcher)!);
        Directory.CreateDirectory(Path.Combine(contents, "Resources"));
        File.WriteAllText(Path.Combine(contents, "Info.plist"), Plist(AppInfo.Version));
        File.WriteAllBytes(Path.Combine(contents, "Resources", "KanbanShift.icns"), Icon(SystemTrayIcon.LoadEmbeddedIconBytes()));
        File.WriteAllText(launcher, script);
        File.SetUnixFileMode(launcher, (UnixFileMode)0b111_101_101);
        return true;
    }

    /// <summary>Without the native flag macOS offers to install Rosetta, because it cannot tell the processor of a script.</summary>
    private static string Plist(string version) =>
        $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
            <key>CFBundleName</key><string>KanbanShift</string>
            <key>CFBundleIdentifier</key><string>io.github.dattrong0512.kanbanshift</string>
            <key>CFBundleExecutable</key><string>KanbanShift</string>
            <key>CFBundleIconFile</key><string>KanbanShift</string>
            <key>CFBundlePackageType</key><string>APPL</string>
            <key>CFBundleShortVersionString</key><string>{SecurityElement.Escape(version)}</string>
            <key>LSUIElement</key><true/>
            <key>LSRequiresNativeExecution</key><true/>
        </dict>
        </plist>

        """;

    /// <summary>An .icns file with the 256 pixel PNG of the Windows icon.</summary>
    internal static byte[] Icon(byte[] ico)
    {
        var (_, _, offset, size) = SystemTrayIcon.ParseIcoDirectory(ico).Single(image => image.Width == 256);
        var icns = new byte[16 + size];
        "icns"u8.CopyTo(icns);
        BinaryPrimitives.WriteUInt32BigEndian(icns.AsSpan(4), (uint)icns.Length);
        "ic08"u8.CopyTo(icns.AsSpan(8));
        BinaryPrimitives.WriteUInt32BigEndian(icns.AsSpan(12), size + 8);
        ico.AsSpan((int)offset, (int)size).CopyTo(icns.AsSpan(16));
        return icns;
    }
}
