using System.Diagnostics;
using KanbanShift.Infrastructure.Windows;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanShift.Tests;

public sealed class SystemTrayIconTests
{
    [Theory]
    [InlineData(false, true, null, null, true)]
    [InlineData(false, true, "", "", true)]
    [InlineData(false, true, "   ", "   ", true)]
    [InlineData(false, true, "false", null, true)]
    [InlineData(false, true, "FALSE", null, true)]
    [InlineData(false, true, "0", null, true)]
    [InlineData(false, true, null, "false", true)]
    [InlineData(false, true, null, "0", true)]
    [InlineData(false, true, "no", "off", true)]
    [InlineData(true, true, null, null, false)]
    [InlineData(false, false, null, null, false)]
    [InlineData(false, true, "true", null, false)]
    [InlineData(false, true, "1", null, false)]
    [InlineData(false, true, null, "1", false)]
    [InlineData(false, true, null, "true", false)]
    public void ShouldStart_gates_on_noBrowser_interactive_CI_and_noTray(
        bool noBrowser,
        bool userInteractive,
        string? ci,
        string? noTray,
        bool expected)
    {
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["CI"] = ci,
            ["KANBANSHIFT_NO_TRAY"] = noTray,
        };

        var actual = SystemTrayIcon.ShouldStart(
            noBrowser,
            userInteractive,
            key => env.GetValueOrDefault(key));

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ShouldStart_returns_false_for_noBrowser_in_current_process()
    {
        Assert.False(SystemTrayIcon.ShouldStart(noBrowser: true));
    }

    [Fact]
    public void FormatTooltip_includes_version_and_origin_and_caps_at_win32_limit()
    {
        var normal = SystemTrayIcon.FormatTooltip("0.7.1", "http://127.0.0.1:54321");
        Assert.Equal("KanbanShift 0.7.1 (http://127.0.0.1:54321)", normal);

        var oversized = SystemTrayIcon.FormatTooltip("0.7.1", "http://127.0.0.1:" + new string('9', 200));
        Assert.Equal(SystemTrayIcon.MaxTooltipLength, oversized.Length);
    }

    [Fact(Skip = "Windows only", SkipUnless = nameof(TestOs.IsWindows), SkipType = typeof(TestOs))]
    public void Win32_x64_struct_layouts_match_platform_sizes()
    {
        Assert.Equal(976, SystemTrayIcon.NotifyIconDataSize);
        Assert.Equal(80, SystemTrayIcon.WindowClassExSize);
    }

    [Fact(Skip = "Windows only", SkipUnless = nameof(TestOs.IsWindows), SkipType = typeof(TestOs))]
    public void Embedded_ico_contains_multi_resolution_png_frames_and_creates_clean_hicons()
    {
        var bytes = SystemTrayIcon.LoadEmbeddedIconBytes();
        Assert.NotEmpty(bytes);

        var entries = SystemTrayIcon.ParseIcoDirectory(bytes);
        Assert.Equal(4, entries.Count);
        Assert.Equal([(16, 16), (32, 32), (48, 48), (256, 256)], entries.Select(e => (e.Width, e.Height)).ToArray());

        ReadOnlySpan<byte> pngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        foreach (var entry in entries)
        {
            Assert.True(entry.Size >= (uint)pngSignature.Length);
            Assert.True(entry.Offset + entry.Size <= (uint)bytes.Length);
            Assert.True(bytes.AsSpan((int)entry.Offset, pngSignature.Length).SequenceEqual(pngSignature));
        }

        foreach (var size in new[] { 16, 32, 48, 256 })
        {
            var hIcon = SystemTrayIcon.CreateIconFromIcoBytes(bytes, size, size);
            Assert.NotEqual(0, hIcon);
            Assert.True(SystemTrayIcon.DestroyIconHandle(hIcon));
        }
    }

    [Fact]
    public void CreateIconFromIcoBytes_returns_zero_for_invalid_data()
    {
        Assert.Equal(0, SystemTrayIcon.CreateIconFromIcoBytes([], 16, 16));
        Assert.Equal(0, SystemTrayIcon.CreateIconFromIcoBytes([0, 0, 2, 0, 1, 0], 16, 16));
        Assert.Equal(0, SystemTrayIcon.CreateIconFromIcoBytes([0, 0, 1, 0, 1, 0, 16, 16], 16, 16));
    }

    [Fact]
    public void TryStart_returns_null_when_noBrowser_is_set()
    {
        using var tray = SystemTrayIcon.TryStart(
            "0.7.1",
            "http://127.0.0.1:54321",
            onOpenBrowser: static () => { },
            onExit: static () => { },
            logger: NullLogger.Instance,
            noBrowser: true);

        Assert.Null(tray);
    }

    [Fact(Skip = "Windows only", SkipUnless = nameof(TestOs.IsWindows), SkipType = typeof(TestOs))]
    public void Start_and_dispose_complete_cleanly_and_quickly()
    {
        var previousNoTray = Environment.GetEnvironmentVariable("KANBANSHIFT_NO_TRAY");
        try
        {
            Environment.SetEnvironmentVariable("KANBANSHIFT_NO_TRAY", "1");
            Assert.False(SystemTrayIcon.ShouldStart(noBrowser: false));
            using var suppressed = SystemTrayIcon.TryStart(
                "0.7.1",
                "http://127.0.0.1:54321",
                onOpenBrowser: static () => { },
                onExit: static () => { },
                logger: NullLogger.Instance);
            Assert.Null(suppressed);
        }
        finally
        {
            Environment.SetEnvironmentVariable("KANBANSHIFT_NO_TRAY", previousNoTray);
        }

        if (!Environment.UserInteractive || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CI")))
        {
            return;
        }

        using var opened = new ManualResetEventSlim(false);
        var sw = Stopwatch.StartNew();
        var tray = SystemTrayIcon.TryStartCore(
            "0.7.1",
            "http://127.0.0.1:54321",
            onOpenBrowser: () => opened.Set(),
            onExit: static () => { },
            logger: NullLogger.Instance);

        if (SystemTrayIcon.HasExplorerTaskbar())
        {
            Assert.NotNull(tray);
            Assert.NotEqual(0, tray.WindowHandle);
            Assert.True(tray.IsIconAdded);

            Assert.True(SystemTrayIcon.PostWindowMessage(
                tray.WindowHandle,
                SystemTrayIcon.TrayCallbackMessage,
                0,
                (nint)SystemTrayIcon.WmLeftButtonDoubleClick));
            Assert.True(opened.Wait(TimeSpan.FromSeconds(2)), "Expected double-click message to invoke onOpenBrowser.");

            var taskbarCreated = SystemTrayIcon.RegisterTaskbarCreatedMessage();
            if (taskbarCreated != 0)
            {
                Assert.True(SystemTrayIcon.PostWindowMessage(tray.WindowHandle, taskbarCreated, 0, 0));
            }
        }

        if (tray is not null)
        {
            tray.Dispose();
            Assert.False(tray.IsIconAdded);
            Assert.Equal(0, tray.WindowHandle);
            // Second dispose must be a fast, safe no-op.
            tray.Dispose();
        }

        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Tray start+dispose took {sw.Elapsed.TotalMilliseconds:F0} ms");
    }

    [Fact(Skip = "Windows only", SkipUnless = nameof(TestOs.IsWindows), SkipType = typeof(TestOs))]
    public void TryStartCore_startup_timeout_before_hwnd_publication_aborts_cleanly_without_leaking_thread()
    {
        using var enteredHook = new ManualResetEventSlim(false);
        using var releaseHook = new ManualResetEventSlim(false);
        Thread? trayThread = null;

        try
        {
            var tray = SystemTrayIcon.TryStartCore(
                "0.8.0",
                "http://127.0.0.1:54321",
                onOpenBrowser: static () => { },
                onExit: static () => { },
                logger: NullLogger.Instance,
                startupTimeout: TimeSpan.FromMilliseconds(150),
                beforePublishWindowForTest: () =>
                {
                    enteredHook.Set();
                    releaseHook.Wait(TimeSpan.FromSeconds(5));
                },
                onThreadCreatedForTest: t => trayThread = t);

            Assert.Null(tray);
            Assert.NotNull(trayThread);
            Assert.True(enteredHook.Wait(TimeSpan.FromSeconds(5)), "Expected tray thread to reach window publication barrier.");

            releaseHook.Set();
            Assert.True(trayThread!.Join(TimeSpan.FromSeconds(5)), "Tray thread leaked instead of exiting after early Dispose.");
            Assert.False(trayThread.IsAlive);
        }
        finally
        {
            releaseHook.Set();
        }
    }
}
