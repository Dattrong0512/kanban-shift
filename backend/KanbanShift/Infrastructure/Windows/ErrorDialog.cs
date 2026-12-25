using System.Runtime.InteropServices;
using KanbanShift.Infrastructure.MacOs;

namespace KanbanShift.Infrastructure.Windows;

/// <summary>Shows a failed start when there is no terminal that could.</summary>
internal static partial class ErrorDialog
{
    private const uint MB_ICONERROR = 0x10;
    private const uint MB_SETFOREGROUND = 0x10000;

    public static void Show(string text)
    {
        if (OperatingSystem.IsMacOS())
        {
            AppleScript.Error(text);
            return;
        }

        _ = MessageBoxW(0, text, "KanbanShift", MB_ICONERROR | MB_SETFOREGROUND);
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(nint owner, string text, string caption, uint type);
}
