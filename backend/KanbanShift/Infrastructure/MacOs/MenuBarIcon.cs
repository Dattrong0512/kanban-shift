using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Infrastructure.MacOs;

/// <summary>KanbanShift in the menu bar: open it, or stop it. The same menu as the icon next to the clock on Windows.</summary>
internal static partial class MenuBarIcon
{
    private const string AppKit = "/System/Library/Frameworks/AppKit.framework/AppKit";
    private const nint Accessory = 1; // No icon in the Dock and no menu of its own.
    private const double VariableLength = -1;
    private static Action? _open;
    private static Action? _browser;
    private static Action? _stop;

    /// <param name="onOpenBrowser">Null when <paramref name="onOpen"/> opens the browser already.</param>
    public static void Start(string title, Action onOpen, Action? onOpenBrowser, Action onExit, ILogger? logger)
    {
        if (!HasDesktop())
        {
            logger?.LogDebug("No menu bar in this session.");
            return;
        }

        _open = onOpen;
        _browser = onOpenBrowser;
        _stop = onExit;
        MainThread.RunUntilExit(() => Run(title));
    }

    /// <summary>False over SSH, where AppKit would end the process.</summary>
    public static bool HasDesktop()
    {
        var session = CGSessionCopyCurrentDictionary();
        if (session == 0)
        {
            return false;
        }

        CFRelease(session);
        return true;
    }

    private static unsafe void Run(string title)
    {
        NativeLibrary.Load(AppKit);
        var app = ObjectiveC.Call(ObjectiveC.Class("NSApplication"), "sharedApplication");
        ObjectiveC.Call(app, "setActivationPolicy:", Accessory);

        var type = ObjectiveC.AllocateClass(ObjectiveC.Class("NSObject"), "KanbanShiftMenu", 0);
        ObjectiveC.AddMethod(type, ObjectiveC.Selector("openKanbanShift:"), (nint)(delegate* unmanaged<nint, nint, nint, void>)&OnOpen, "v@:@");
        ObjectiveC.AddMethod(type, ObjectiveC.Selector("openInBrowser:"), (nint)(delegate* unmanaged<nint, nint, nint, void>)&OnBrowser, "v@:@");
        ObjectiveC.AddMethod(type, ObjectiveC.Selector("stopKanbanShift:"), (nint)(delegate* unmanaged<nint, nint, nint, void>)&OnStop, "v@:@");
        ObjectiveC.RegisterClass(type);
        var target = ObjectiveC.Call(type, "new");

        var menu = ObjectiveC.Call(ObjectiveC.Class("NSMenu"), "new");
        AddItem(menu, title, null, 0);
        ObjectiveC.Call(menu, "addItem:", ObjectiveC.Call(ObjectiveC.Class("NSMenuItem"), "separatorItem"));
        AddItem(menu, "Open KanbanShift", "openKanbanShift:", target);
        if (_browser is not null)
        {
            AddItem(menu, "Open in browser", "openInBrowser:", target);
        }

        AddItem(menu, "Stop KanbanShift", "stopKanbanShift:", target);

        var bar = ObjectiveC.Call(ObjectiveC.Class("NSStatusBar"), "systemStatusBar");
        var item = ObjectiveC.Call(ObjectiveC.Call(bar, "statusItemWithLength:", VariableLength), "retain");
        var button = ObjectiveC.Call(item, "button");
        var image = ObjectiveC.Call(ObjectiveC.Class("NSImage"), "imageWithSystemSymbolName:accessibilityDescription:",
            ObjectiveC.Text("rectangle.split.3x1.fill"), ObjectiveC.Text("KanbanShift"));
        ObjectiveC.Call(button, "setImage:", image);
        ObjectiveC.Call(button, "setToolTip:", ObjectiveC.Text(title));
        ObjectiveC.Call(item, "setMenu:", menu);
        ObjectiveC.Call(app, "run");
    }

    /// <summary>An item without an action is gray.</summary>
    private static void AddItem(nint menu, string title, string? action, nint target)
    {
        var item = ObjectiveC.Call(menu, "addItemWithTitle:action:keyEquivalent:", ObjectiveC.Text(title), action is null ? 0 : ObjectiveC.Selector(action), ObjectiveC.Text(""));
        ObjectiveC.Call(item, "setTarget:", target);
    }

    [UnmanagedCallersOnly]
    private static void OnOpen(nint self, nint selector, nint sender) => Task.Run(() => _open?.Invoke());

    [UnmanagedCallersOnly]
    private static void OnBrowser(nint self, nint selector, nint sender) => Task.Run(() => _browser?.Invoke());

    [UnmanagedCallersOnly]
    private static void OnStop(nint self, nint selector, nint sender) => Task.Run(() => _stop?.Invoke());

    [LibraryImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static partial nint CGSessionCopyCurrentDictionary();

    [LibraryImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static partial void CFRelease(nint item);
}
