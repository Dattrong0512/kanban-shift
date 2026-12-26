using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using KanbanShift.Infrastructure.MacOs;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Infrastructure.Windows;

/// <param name="Open">Also for a double click.</param>
/// <param name="Stop">Returns false when the user changed their mind.</param>
internal sealed record TrayActions(Action Open, Func<bool> Stop)
{
    /// <summary>Null when <see cref="Open"/> opens the browser already. Read each time the menu opens.</summary>
    public Func<Action?> OpenInBrowser { get; init; } = static () => null;
}

/// <summary>
/// Pure Win32 native Windows system tray icon (D2, zero WinForms/WPF dependencies).
/// Runs its own hidden window and message loop on a dedicated background thread.
/// </summary>
internal sealed partial class SystemTrayIcon : IDisposable
{
    internal const string EmbeddedIconResourceName = "Assets/kanbanshift.ico";
    internal const int MaxTooltipLength = 127;
    internal const uint TrayCallbackMessage = Native.WM_APP + 1;
    internal const uint WmLeftButtonDoubleClick = Native.WM_LBUTTONDBLCLK;

    private const uint TrayIconId = 1;
    private const uint CmdHeader = 1000;
    private const uint CmdOpen = 1001;
    private const uint CmdExit = 1002;
    private const uint CmdBrowser = 1003;
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(2);

    [ThreadStatic]
    private static SystemTrayIcon? s_threadInstance;

    private readonly string _displayVersion;
    private readonly string _tooltip;
    private readonly TrayActions _actions;
    private readonly ILogger? _logger;
    private readonly Thread _thread;
    private readonly Action? _beforePublishWindowForTest;
    private readonly object _iconGate = new();
    private readonly Lock _stateLock = new();
    private nint _hwnd;
    private nint _hIcon;
    private uint _taskbarCreatedMessage;
    private bool _iconAdded;
    private bool _menuOpen;
    private bool _disposed;

    private SystemTrayIcon(
        string version,
        string endpointOrigin,
        TrayActions actions,
        ILogger? logger,
        TaskCompletionSource<bool> ready,
        Action? beforePublishWindowForTest = null)
    {
        _displayVersion = version.Trim().TrimStart('v', 'V');
        _tooltip = FormatTooltip(version, endpointOrigin);
        _actions = actions;
        _logger = logger;
        _beforePublishWindowForTest = beforePublishWindowForTest;
        _thread = new Thread(() => RunMessageLoop(ready))
        {
            IsBackground = true,
            Name = "KanbanShift.Tray",
        };
    }

    internal static bool ShouldStart(bool noBrowser) =>
        ShouldStart(noBrowser, Environment.UserInteractive, Environment.GetEnvironmentVariable);

    internal static bool ShouldStart(bool noBrowser, bool userInteractive, Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        if (noBrowser || !userInteractive)
        {
            return false;
        }

        if (IsEnvTruthy(getEnvironmentVariable("CI")))
        {
            return false;
        }

        if (IsEnvTruthy(getEnvironmentVariable("KANBANSHIFT_NO_TRAY")))
        {
            return false;
        }

        return true;
    }

    private static bool IsEnvTruthy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        return !trimmed.Equals("0", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Equals("false", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Equals("no", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Equals("off", StringComparison.OrdinalIgnoreCase);
    }

    internal static string FormatTooltip(string version, string endpointOrigin)
    {
        var text = $"KanbanShift {version} ({endpointOrigin})";
        if (text.Length > MaxTooltipLength)
        {
            return text[..MaxTooltipLength];
        }

        return text;
    }

    internal static SystemTrayIcon? TryStart(
        string version,
        string endpointOrigin,
        TrayActions actions,
        ILogger? logger = null,
        bool noBrowser = false)
    {
        if (!ShouldStart(noBrowser))
        {
            return null;
        }

        if (OperatingSystem.IsMacOS())
        {
            MenuBarIcon.Start(FormatTooltip(version, endpointOrigin), actions.Open, actions.OpenInBrowser(), () => actions.Stop(), logger);
            return null;
        }

        return TryStartCore(version, endpointOrigin, actions, logger);
    }

    internal static SystemTrayIcon? TryStartCore(
        string version,
        string endpointOrigin,
        TrayActions actions,
        ILogger? logger = null) =>
        TryStartCore(version, endpointOrigin, actions, logger, StartupTimeout, null, null);

    internal static SystemTrayIcon? TryStartCore(
        string version,
        string endpointOrigin,
        TrayActions actions,
        ILogger? logger,
        TimeSpan startupTimeout,
        Action? beforePublishWindowForTest,
        Action<Thread>? onThreadCreatedForTest)
    {
        ArgumentNullException.ThrowIfNull(actions);

        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tray = new SystemTrayIcon(version, endpointOrigin, actions, logger, ready, beforePublishWindowForTest);
        onThreadCreatedForTest?.Invoke(tray._thread);
        try
        {
            tray._thread.Start();
            var started = ready.Task.Wait(startupTimeout) && ready.Task.Result;
            if (!started)
            {
                tray.Dispose();
                return null;
            }

            return tray;
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "System tray could not be started.");
            tray.Dispose();
            return null;
        }
    }

    internal static byte[] LoadEmbeddedIconBytes()
    {
        using var stream = typeof(SystemTrayIcon).Assembly.GetManifestResourceStream(EmbeddedIconResourceName)
            ?? throw new InvalidOperationException($"Missing embedded icon resource '{EmbeddedIconResourceName}'.");
        using var memory = new MemoryStream((int)stream.Length);
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    internal static IReadOnlyList<(int Width, int Height, uint Offset, uint Size)> ParseIcoDirectory(ReadOnlySpan<byte> icoBytes)
    {
        const int headerSize = 6;
        const int entrySize = 16;

        if (icoBytes.Length < headerSize)
        {
            return [];
        }

        var reserved = BinaryPrimitives.ReadUInt16LittleEndian(icoBytes[..2]);
        var type = BinaryPrimitives.ReadUInt16LittleEndian(icoBytes[2..4]);
        var count = BinaryPrimitives.ReadUInt16LittleEndian(icoBytes[4..6]);
        if (reserved != 0 || type != 1 || count == 0 || icoBytes.Length < headerSize + count * entrySize)
        {
            return [];
        }

        var entries = new List<(int Width, int Height, uint Offset, uint Size)>(count);
        for (var i = 0; i < count; i++)
        {
            var entryOffset = headerSize + i * entrySize;
            var width = icoBytes[entryOffset] == 0 ? 256 : icoBytes[entryOffset];
            var height = icoBytes[entryOffset + 1] == 0 ? 256 : icoBytes[entryOffset + 1];
            var size = BinaryPrimitives.ReadUInt32LittleEndian(icoBytes.Slice(entryOffset + 8, 4));
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(icoBytes.Slice(entryOffset + 12, 4));
            entries.Add((width, height, offset, size));
        }

        return entries;
    }

    internal static unsafe nint CreateIconFromIcoBytes(ReadOnlySpan<byte> icoBytes, int width, int height)
    {
        const int headerSize = 6;
        const int iconDirEntrySize = 16;
        const int grpIconDirEntrySize = 14;

        if (icoBytes.Length < headerSize)
        {
            return 0;
        }

        var reserved = BinaryPrimitives.ReadUInt16LittleEndian(icoBytes[..2]);
        var type = BinaryPrimitives.ReadUInt16LittleEndian(icoBytes[2..4]);
        var count = BinaryPrimitives.ReadUInt16LittleEndian(icoBytes[4..6]);
        if (reserved != 0 || type != 1 || count == 0 || icoBytes.Length < headerSize + count * iconDirEntrySize)
        {
            return 0;
        }

        // Convert 16-byte ICO directory entries into 14-byte GRPICONDIR entries with 1-based resource IDs
        // as required by Win32 LookupIconIdFromDirectoryEx.
        var grpDir = new byte[headerSize + count * grpIconDirEntrySize];
        BinaryPrimitives.WriteUInt16LittleEndian(grpDir.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(grpDir.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(grpDir.AsSpan(4, 2), count);

        for (var i = 0; i < count; i++)
        {
            var srcOffset = headerSize + i * iconDirEntrySize;
            var dstOffset = headerSize + i * grpIconDirEntrySize;
            icoBytes.Slice(srcOffset, 12).CopyTo(grpDir.AsSpan(dstOffset, 12));
            BinaryPrimitives.WriteUInt16LittleEndian(grpDir.AsSpan(dstOffset + 12, 2), (ushort)(i + 1));
        }

        int selectedId;
        fixed (byte* grpPtr = grpDir)
        {
            selectedId = Native.LookupIconIdFromDirectoryEx((nint)grpPtr, true, width, height, Native.LR_DEFAULTCOLOR);
        }

        if (selectedId <= 0 || selectedId > count)
        {
            return 0;
        }

        var selectedEntryOffset = headerSize + (selectedId - 1) * iconDirEntrySize;
        var bytesInRes = BinaryPrimitives.ReadUInt32LittleEndian(icoBytes.Slice(selectedEntryOffset + 8, 4));
        var imageOffset = BinaryPrimitives.ReadUInt32LittleEndian(icoBytes.Slice(selectedEntryOffset + 12, 4));
        if (bytesInRes == 0 || imageOffset > (uint)icoBytes.Length || bytesInRes > (uint)icoBytes.Length - imageOffset)
        {
            return 0;
        }

        fixed (byte* icoPtr = icoBytes)
        {
            return Native.CreateIconFromResourceEx(
                (nint)(icoPtr + imageOffset),
                bytesInRes,
                true,
                Native.IconResourceVersion,
                width,
                height,
                Native.LR_DEFAULTCOLOR);
        }
    }

    internal static bool DestroyIconHandle(nint hIcon) => hIcon != 0 && Native.DestroyIcon(hIcon);

    internal static unsafe int NotifyIconDataSize => sizeof(Native.NOTIFYICONDATAW);

    internal static unsafe int WindowClassExSize => sizeof(Native.WNDCLASSEXW);

    internal nint WindowHandle
    {
        get
        {
            lock (_stateLock)
            {
                return _hwnd;
            }
        }
    }

    private bool IsDisposed()
    {
        lock (_stateLock)
        {
            return _disposed;
        }
    }

    internal bool IsIconAdded
    {
        get
        {
            lock (_iconGate)
            {
                return _iconAdded;
            }
        }
    }

    internal static bool HasExplorerTaskbar() => Native.FindWindowW("Shell_TrayWnd", null) != 0;

    internal static uint RegisterTaskbarCreatedMessage() => Native.RegisterWindowMessageW("TaskbarCreated");

    internal static bool PostWindowMessage(nint hwnd, uint msg, nuint wParam, nint lParam) =>
        Native.PostMessageW(hwnd, msg, wParam, lParam);

    public void Dispose()
    {
        nint hwnd;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            hwnd = _hwnd;
        }

        if (hwnd != 0)
        {
            // Cancel any open popup menu before closing so TrackPopupMenuEx unwinds immediately.
            _ = Native.PostMessageW(hwnd, Native.WM_CANCELMODE, 0, 0);
            _ = Native.PostMessageW(hwnd, Native.WM_CLOSE, 0, 0);
        }

        if (_thread.IsAlive && Environment.CurrentManagedThreadId != _thread.ManagedThreadId)
        {
            _thread.Join(ShutdownTimeout);
        }

        // Guarantee no lingering ghost icon remains in the notification area.
        RemoveTrayIcon();
    }

    private void RunMessageLoop(TaskCompletionSource<bool> ready)
    {
        s_threadInstance = this;
        nint hInstance = 0;
        string? className = null;
        var classRegistered = false;

        try
        {
            if (IsDisposed())
            {
                return;
            }

            hInstance = Native.GetModuleHandleW(null);
            className = $"KanbanShift.Tray.{Guid.NewGuid():N}";
            _taskbarCreatedMessage = Native.RegisterWindowMessageW("TaskbarCreated");

            var cx = Native.GetSystemMetrics(Native.SM_CXSMICON);
            var cy = Native.GetSystemMetrics(Native.SM_CYSMICON);
            if (cx <= 0 || cy <= 0)
            {
                cx = 16;
                cy = 16;
            }

            _hIcon = CreateIconFromIcoBytes(LoadEmbeddedIconBytes(), cx, cy);
            if (_hIcon == 0)
            {
                _logger?.LogDebug("System tray icon handle creation failed.");
                return;
            }

            if (!RegisterWindowClass(hInstance, className))
            {
                _logger?.LogDebug("System tray window class registration failed (Win32 error {Error}).", Marshal.GetLastPInvokeError());
                return;
            }

            classRegistered = true;
            var hwnd = Native.CreateWindowExW(
                Native.WS_EX_TOOLWINDOW,
                className,
                "KanbanShift",
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                hInstance,
                0);

            if (hwnd == 0)
            {
                _logger?.LogDebug("System tray hidden window creation failed (Win32 error {Error}).", Marshal.GetLastPInvokeError());
                return;
            }

            _beforePublishWindowForTest?.Invoke();

            bool disposedBeforePublish;
            lock (_stateLock)
            {
                disposedBeforePublish = _disposed;
                if (!disposedBeforePublish)
                {
                    _hwnd = hwnd;
                }
            }

            if (disposedBeforePublish)
            {
                _ = Native.DestroyWindow(hwnd);
                return;
            }

            if (!AddTrayIcon())
            {
                _logger?.LogDebug("Shell_NotifyIconW(NIM_ADD) failed; tray unavailable in this session.");
                return;
            }

            if (IsDisposed())
            {
                return;
            }

            ready.TrySetResult(true);

            while (!IsDisposed() && Native.GetMessageW(out var msg, 0, 0, 0) > 0)
            {
                _ = Native.TranslateMessage(in msg);
                _ = Native.DispatchMessageW(in msg);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "System tray loop exited unexpectedly.");
        }
        finally
        {
            RemoveTrayIcon();
            nint hwnd;
            lock (_stateLock)
            {
                hwnd = _hwnd;
                _hwnd = 0;
            }

            if (hwnd != 0)
            {
                _ = Native.DestroyWindow(hwnd);
            }

            var hIcon = Interlocked.Exchange(ref _hIcon, 0);
            if (hIcon != 0)
            {
                _ = Native.DestroyIcon(hIcon);
            }

            if (classRegistered && className is not null)
            {
                _ = Native.UnregisterClassW(className, hInstance);
            }

            ready.TrySetResult(false);
            s_threadInstance = null;
        }
    }

    private static unsafe bool RegisterWindowClass(nint hInstance, string className)
    {
        fixed (char* classNamePtr = className)
        {
            var wc = new Native.WNDCLASSEXW
            {
                cbSize = (uint)sizeof(Native.WNDCLASSEXW),
                lpfnWndProc = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint>)&WndProc,
                hInstance = hInstance,
                lpszClassName = (nint)classNamePtr,
            };

            return Native.RegisterClassExW(in wc) != 0;
        }
    }

    private bool AddTrayIcon()
    {
        lock (_iconGate)
        {
            nint hwnd;
            bool disposed;
            lock (_stateLock)
            {
                hwnd = _hwnd;
                disposed = _disposed;
            }

            if (disposed || hwnd == 0 || _hIcon == 0)
            {
                return false;
            }

            var nid = CreateNotifyIconData(hwnd, includeIconAndTip: true);
            if (Native.Shell_NotifyIconW(Native.NIM_ADD, in nid))
            {
                _iconAdded = true;
                return true;
            }

            if (_iconAdded && Native.Shell_NotifyIconW(Native.NIM_MODIFY, in nid))
            {
                return true;
            }

            return false;
        }
    }

    private void RemoveTrayIcon()
    {
        lock (_iconGate)
        {
            nint hwnd;
            lock (_stateLock)
            {
                hwnd = _hwnd;
            }

            if (!_iconAdded || hwnd == 0)
            {
                return;
            }

            var nid = CreateNotifyIconData(hwnd, includeIconAndTip: false);
            _ = Native.Shell_NotifyIconW(Native.NIM_DELETE, in nid);
            _iconAdded = false;
        }
    }

    private unsafe Native.NOTIFYICONDATAW CreateNotifyIconData(nint hwnd, bool includeIconAndTip)
    {
        var nid = new Native.NOTIFYICONDATAW
        {
            cbSize = (uint)sizeof(Native.NOTIFYICONDATAW),
            hWnd = hwnd,
            uID = TrayIconId,
        };

        if (includeIconAndTip)
        {
            nid.uFlags = Native.NIF_MESSAGE | Native.NIF_ICON | Native.NIF_TIP;
            nid.uCallbackMessage = TrayCallbackMessage;
            nid.hIcon = _hIcon;
            var len = Math.Min(_tooltip.Length, MaxTooltipLength);
            for (var i = 0; i < len; i++)
            {
                nid.szTip[i] = _tooltip[i];
            }

            nid.szTip[len] = 0;
        }

        return nid;
    }

    private void ShowContextMenu(nint hwnd)
    {
        if (_menuOpen)
        {
            return;
        }

        _menuOpen = true;
        try
        {
            var menu = Native.CreatePopupMenu();
            if (menu == 0)
            {
                return;
            }

            uint command;
            var inBrowser = _actions.OpenInBrowser();
            try
            {
                _ = Native.AppendMenuW(menu, Native.MF_STRING | Native.MF_DISABLED | Native.MF_GRAYED, CmdHeader, $"KanbanShift v{_displayVersion}");
                _ = Native.AppendMenuW(menu, Native.MF_STRING, CmdOpen, "Open KanbanShift");
                _ = Native.SetMenuDefaultItem(menu, CmdOpen, 0);
                if (inBrowser is not null)
                {
                    _ = Native.AppendMenuW(menu, Native.MF_STRING, CmdBrowser, "Open in browser");
                }

                _ = Native.AppendMenuW(menu, Native.MF_SEPARATOR, 0, null);
                _ = Native.AppendMenuW(menu, Native.MF_STRING, CmdExit, "Stop KanbanShift");

                _ = Native.GetCursorPos(out var pt);
                _ = Native.SetForegroundWindow(hwnd);
                command = Native.TrackPopupMenuEx(
                    menu,
                    Native.TPM_RIGHTBUTTON | Native.TPM_NONOTIFY | Native.TPM_RETURNCMD,
                    pt.X,
                    pt.Y,
                    hwnd,
                    0);

                // KB135788: post WM_NULL after TrackPopupMenuEx so clicking outside dismisses the menu cleanly.
                _ = Native.PostMessageW(hwnd, Native.WM_NULL, 0, 0);
            }
            finally
            {
                _ = Native.DestroyMenu(menu);
            }

            if (command == CmdOpen)
            {
                Invoke(_actions.Open);
            }
            else if (command == CmdBrowser && inBrowser is not null)
            {
                Invoke(inBrowser);
            }
            else if (command == CmdExit)
            {
                Invoke(Stop);
            }
        }
        finally
        {
            _menuOpen = false;
        }
    }

    /// <summary>Not on the thread of the menu: an action can take a while, and the stop action can ask.</summary>
    private void Invoke(Action action)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "A tray action failed.");
            }
        });
    }

    private void Stop()
    {
        if (_actions.Stop())
        {
            RemoveTrayIcon();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        var instance = s_threadInstance;
        if (instance is null)
        {
            return Native.DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        try
        {
            if (msg == TrayCallbackMessage)
            {
                var mouseMessage = (uint)((long)lParam & 0xFFFF);
                if (mouseMessage == Native.WM_LBUTTONDBLCLK)
                {
                    instance.Invoke(instance._actions.Open);
                    return 0;
                }

                if (mouseMessage == Native.WM_RBUTTONUP || mouseMessage == Native.WM_CONTEXTMENU)
                {
                    instance.ShowContextMenu(hwnd);
                    return 0;
                }

                return 0;
            }

            if (instance._taskbarCreatedMessage != 0 && msg == instance._taskbarCreatedMessage)
            {
                _ = instance.AddTrayIcon();
                return 0;
            }

            if (msg == Native.WM_CLOSE)
            {
                instance.RemoveTrayIcon();
                _ = Native.DestroyWindow(hwnd);
                return 0;
            }

            if (msg == Native.WM_DESTROY)
            {
                instance.RemoveTrayIcon();
                lock (instance._stateLock)
                {
                    instance._hwnd = 0;
                }

                Native.PostQuitMessage(0);
                return 0;
            }
        }
        catch (Exception ex)
        {
            instance._logger?.LogDebug(ex, "Unhandled exception in system tray window procedure.");
        }

        return Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static partial class Native
    {
        internal const uint WM_NULL = 0x0000;
        internal const uint WM_DESTROY = 0x0002;
        internal const uint WM_CLOSE = 0x0010;
        internal const uint WM_CANCELMODE = 0x001F;
        internal const uint WM_CONTEXTMENU = 0x007B;
        internal const uint WM_LBUTTONDBLCLK = 0x0203;
        internal const uint WM_RBUTTONUP = 0x0205;
        internal const uint WM_APP = 0x8000;

        internal const uint WS_EX_TOOLWINDOW = 0x00000080;

        internal const uint NIM_ADD = 0x00000000;
        internal const uint NIM_MODIFY = 0x00000001;
        internal const uint NIM_DELETE = 0x00000002;

        internal const uint NIF_MESSAGE = 0x00000001;
        internal const uint NIF_ICON = 0x00000002;
        internal const uint NIF_TIP = 0x00000004;

        internal const uint MF_STRING = 0x00000000;
        internal const uint MF_GRAYED = 0x00000001;
        internal const uint MF_DISABLED = 0x00000002;
        internal const uint MF_SEPARATOR = 0x00000800;

        internal const uint TPM_RIGHTBUTTON = 0x0002;
        internal const uint TPM_NONOTIFY = 0x0080;
        internal const uint TPM_RETURNCMD = 0x0100;

        internal const int SM_CXSMICON = 49;
        internal const int SM_CYSMICON = 50;
        internal const uint LR_DEFAULTCOLOR = 0x00000000;
        internal const uint IconResourceVersion = 0x00030000;

        [StructLayout(LayoutKind.Sequential)]
        internal struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MSG
        {
            public nint hwnd;
            public uint message;
            public nuint wParam;
            public nint lParam;
            public uint time;
            public POINT pt;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct WNDCLASSEXW
        {
            public uint cbSize;
            public uint style;
            public nint lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public nint hInstance;
            public nint hIcon;
            public nint hCursor;
            public nint hbrBackground;
            public nint lpszMenuName;
            public nint lpszClassName;
            public nint hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal unsafe struct NOTIFYICONDATAW
        {
            public uint cbSize;
            public nint hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public nint hIcon;
            public fixed ushort szTip[128];
            public uint dwState;
            public uint dwStateMask;
            public fixed ushort szInfo[256];
            public uint uTimeoutOrVersion;
            public fixed ushort szInfoTitle[64];
            public uint dwInfoFlags;
            public Guid guidItem;
            public nint hBalloonIcon;
        }

        [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        internal static partial nint GetModuleHandleW(string? lpModuleName);

        [LibraryImport("user32.dll", SetLastError = true)]
        internal static partial ushort RegisterClassExW(in WNDCLASSEXW lpwcx);

        [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool UnregisterClassW(string lpClassName, nint hInstance);

        [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        internal static partial nint CreateWindowExW(
            uint dwExStyle,
            string lpClassName,
            string lpWindowName,
            uint dwStyle,
            int x,
            int y,
            int nWidth,
            int nHeight,
            nint hWndParent,
            nint hMenu,
            nint hInstance,
            nint lpParam);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool DestroyWindow(nint hWnd);

        [LibraryImport("user32.dll")]
        internal static partial nint DefWindowProcW(nint hWnd, uint msg, nuint wParam, nint lParam);

        [LibraryImport("user32.dll", SetLastError = true)]
        internal static partial int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool TranslateMessage(in MSG lpMsg);

        [LibraryImport("user32.dll")]
        internal static partial nint DispatchMessageW(in MSG lpMsg);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

        [LibraryImport("user32.dll")]
        internal static partial void PostQuitMessage(int nExitCode);

        [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        internal static partial nint FindWindowW(string? lpClassName, string? lpWindowName);

        [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        internal static partial uint RegisterWindowMessageW(string lpString);

        [LibraryImport("shell32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool Shell_NotifyIconW(uint dwMessage, in NOTIFYICONDATAW lpData);

        [LibraryImport("user32.dll", SetLastError = true)]
        internal static partial nint CreatePopupMenu();

        [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool AppendMenuW(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool SetMenuDefaultItem(nint hMenu, uint uItem, uint fByPos);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool SetForegroundWindow(nint hWnd);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool GetCursorPos(out POINT lpPoint);

        [LibraryImport("user32.dll", SetLastError = true)]
        internal static partial uint TrackPopupMenuEx(nint hMenu, uint uFlags, int x, int y, nint hWnd, nint lptpm);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool DestroyMenu(nint hMenu);

        [LibraryImport("user32.dll")]
        internal static partial int GetSystemMetrics(int nIndex);

        [LibraryImport("user32.dll", SetLastError = true)]
        internal static partial int LookupIconIdFromDirectoryEx(
            nint presbits,
            [MarshalAs(UnmanagedType.Bool)] bool fIcon,
            int cxDesired,
            int cyDesired,
            uint flags);

        [LibraryImport("user32.dll", SetLastError = true)]
        internal static partial nint CreateIconFromResourceEx(
            nint presbits,
            uint dwResSize,
            [MarshalAs(UnmanagedType.Bool)] bool fIcon,
            uint dwVer,
            int cxDesired,
            int cyDesired,
            uint flags);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool DestroyIcon(nint hIcon);
    }
}
