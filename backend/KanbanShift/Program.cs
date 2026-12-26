// kanban-shift — CLI entry, composition root and startup sequence (D9, D12, D31):
// parse CLI → single instance → app data dir → app Job Object → build host → migrations + process recovery
// → Kestrel 127.0.0.1 → browser.
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using KanbanShift;
using KanbanShift.Cli;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.MacOs;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Infrastructure.Windows;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// The menu bar of macOS needs this first thread.
return OperatingSystem.IsMacOS() ? MainThread.Run(() => RunAsync(args)) : await RunAsync(args);

static async Task<int> RunAsync(string[] args)
{
    try
    {
        Console.OutputEncoding = Encoding.UTF8;
    }
    catch (IOException)
    {
        // No console attached (e.g. started without a terminal).
    }

    var isBackgroundChild = BackgroundStart.TakeChildMark();
    var hasConsole = OperatingSystem.IsWindows() ? Kernel32.GetConsoleWindow() != 0 : LibC.isatty(0) != 0 || LibC.isatty(1) != 0 || LibC.isatty(2) != 0;
    var cli = CliArgs.Parse(args, Environment.CurrentDirectory);
    var identity = new InstanceIdentity();

    switch (cli.Command)
    {
        case CliCommand.Help:
            if (cli.Error is not null)
            {
                Console.Error.WriteLine(cli.Error + Environment.NewLine);
            }

            Console.WriteLine(CliArgs.HelpText);
            return cli.Error is null ? CliCommands.ExitOk : CliCommands.ExitUsage;
        case CliCommand.Version:
            Console.WriteLine(AppInfo.Version);
            return CliCommands.ExitOk;
        case CliCommand.Doctor:
            return await CliCommands.DoctorAsync(Console.Out, identity);
        case CliCommand.Status:
            return await CliCommands.StatusAsync(Console.Out, identity);
        case CliCommand.Stop:
            return await CliCommands.StopAsync(Console.Out, identity);
        case CliCommand.Desktop:
            return await DesktopCommands.StartAsync(cli, identity);
        case CliCommand.StopWhenIdle:
            return await DesktopCommands.StopWhenIdleAsync(identity);
        case CliCommand.Update:
            return await CliCommands.UpdateAsync(Console.Out);
    }

    JobObject? appJob = null;
    if (cli.WaitPid is { } waitPid)
    {
        WaitForPreviousProcessExit(waitPid);
    }

    if (cli.ReplaceExePath is { } replaceTarget)
    {
        if (TryReplaceAndRelaunch(replaceTarget, cli.NoBrowser, ref appJob))
        {
            GC.KeepAlive(appJob);
            return CliCommands.ExitOk;
        }
    }

    var instance = AcquireSingleInstance(identity, retryForRestart: cli.WaitPid is not null);
    if (!instance.IsPrimary)
    {
        // Already running: ask it to open a new tab (and suggest the folder, if one was given), then exit (D12).
        var ok = await InstancePipeClient.SendOpenBrowserAsync(identity, TimeSpan.FromSeconds(5), cli.ProjectPath);
        Console.WriteLine(ok ? $"KanbanShift is already running — opened a new browser tab. (To stop it: {CliArgs.HowToStop})" : "KanbanShift is already running but did not respond.");
        return ok ? CliCommands.ExitOk : CliCommands.ExitProblem;
    }

    var paths = AppPaths.Default();
    if (BackgroundStart.IsWanted(cli, hasConsole, isBackgroundChild))
    {
        instance.Dispose();
        if (await BackgroundStart.RunAsync(cli, identity, paths) is { } exitCode)
        {
            return exitCode;
        }

        instance = AcquireSingleInstance(identity, retryForRestart: true);
    }

    using var held = instance;
    MacShell.UseLoginPath();

    // D9: put ourselves in an app-level job first, so every child/grandchild dies with us.
    // Allow explicit CREATE_BREAKAWAY_FROM_JOB ONLY for the self-updater restart handoff;
    // all normal child jobs keep allowBreakaway = false so agents/hooks/terminals stay locked.
    // Deliberately never disposed: closing the handle (KILL_ON_JOB_CLOSE) would kill this process before Main returns
    // its exit code. Windows closes it when the process exits, which still kills every child.
    if (appJob is null)
    {
        appJob = new JobObject(allowBreakaway: true);
        appJob.AssignCurrentProcess();
    }

    var firstStart = !File.Exists(paths.Database);
    WebApplication? app = null;
    try
    {
        paths.EnsureCreated();
        var config = AppConfig.Load(paths.ConfigFile);
        var port = LastPort.Choose(paths, config.PreferredPort);
        var launch = new LaunchContext();
        launch.SuggestProject(cli.ProjectPath);
        launch.UseDesktop(cli.DesktopExe);

        app = KanbanShiftHost.Build(new KanbanShiftHostOptions(paths, port, identity, Modules: AppModules.All(), Launch: launch, NoBrowser: cli.NoBrowser,
            InstallTools: string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("KANBANSHIFT_HOME"))), args);
        await KanbanShiftHost.InitializeAsync(app);
        await app.StartAsync();
        LastPort.Save(paths, app.Services.GetRequiredService<LocalEndpoint>().Port);
    }
    catch (Exception ex)
    {
        // D31: a failed start (native library, data folder, database) gets a clear message, never a silent crash.
        var report = StartupFailure.Describe(ex, paths);
        var details = StartupFailure.WriteDetails(ex, paths, TimeProvider.System);
        Console.Error.WriteLine(report.Message);
        Console.Error.WriteLine(report.Hint);
        if (details is not null)
        {
            Console.Error.WriteLine($"Details: {details}");
        }

        if (!hasConsole && !cli.NoBrowser && Environment.UserInteractive)
        {
            ErrorDialog.Show($"{report.Message}\n\n{report.Hint}\n\nDetails: {details ?? paths.Logs}");
        }

        if (app is not null)
        {
            try
            {
                await app.DisposeAsync();
            }
            catch (Exception disposeError)
            {
                // Best effort: the start already failed and was reported; a second error here must not replace the exit code.
                StartupFailure.WriteDetails(disposeError, paths, TimeProvider.System);
            }
        }

        return CliCommands.ExitProblem;
    }

    await using var running = app;
    var endpoint = app.Services.GetRequiredService<LocalEndpoint>();
    var browserLauncher = app.Services.GetRequiredService<BrowserLauncher>();
    var launchContext = app.Services.GetRequiredService<LaunchContext>();
    var stop = app.Services.GetRequiredService<AppStop>();
    var trayLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("KanbanShift.Tray");
    // The npm launcher test and tools/release/*.ps1 wait for "listening on".
    Console.WriteLine($"KanbanShift {AppInfo.Version} listening on {endpoint.Origin}  (stop: Ctrl+C)");
    using var tray = !cli.NoBrowser || cli.Background
        ? SystemTrayIcon.TryStart(
            AppInfo.Version,
            endpoint.Origin,
            new TrayActions(() => DesktopCommands.OpenWindow(launchContext, browserLauncher), () => stop.AskAndStopAsync().GetAwaiter().GetResult())
            {
                OpenInBrowser = () => launchContext.DesktopExe is null ? null : () => browserLauncher.OpenNewSession(),
            },
            logger: trayLogger)
        : null;
    if (!cli.NoBrowser)
    {
        browserLauncher.OpenNewSession();
    }
    else
    {
        Console.WriteLine("Browser not opened (--no-browser). Run kanban-shift again to open a tab.");
    }

    // The terminal that started a background process writes this itself.
    if (!isBackgroundChild)
    {
        StartSummary.Write(paths, firstStart, cli.NoBrowser ? null : DesktopShortcut.EnsureForCurrentUser());
    }

    await app.WaitForShutdownAsync();
    GC.KeepAlive(appJob);
    return CliCommands.ExitOk;
}

static void WaitForPreviousProcessExit(int oldPid)
{
    if (oldPid <= 0 || oldPid == Environment.ProcessId)
    {
        return;
    }

    try
    {
        using var previous = Process.GetProcessById(oldPid);
        previous.WaitForExit(30_000);
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
    {
        // Previous process already exited or cannot be opened.
    }
}

static bool TryReplaceAndRelaunch(string replaceTarget, bool noBrowser, ref JobObject? appJob)
{
    var currentExe = Environment.ProcessPath;
    if (!AppUpdater.IsValidReplaceTarget(replaceTarget, currentExe, out var fullTarget, out var parentDir))
    {
        Console.Error.WriteLine($"Ignoring invalid --replace-exe target '{replaceTarget}'; continuing from current binary.");
        return false;
    }

    var fullCurrent = Path.GetFullPath(currentExe!);
    var tempPath = Path.Combine(parentDir, $".kanban-shift.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
    var deadline = Environment.TickCount64 + 5_000;
    Exception? lastError = null;
    var replaced = false;

    try
    {
        while (true)
        {
            try
            {
                File.Copy(fullCurrent, tempPath, overwrite: true);
                File.Move(tempPath, fullTarget, overwrite: true);
                replaced = true;
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lastError = ex;
                if (Environment.TickCount64 >= deadline)
                {
                    break;
                }

                Thread.Sleep(100);
            }
        }
    }
    finally
    {
        if (!replaced)
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort temp cleanup.
            }
        }
    }

    if (!replaced)
    {
        Console.Error.WriteLine($"Could not replace '{fullTarget}' ({lastError?.Message ?? "unknown error"}); continuing from current binary.");
        return false;
    }

    try
    {
        if (appJob is null)
        {
            appJob = new JobObject(allowBreakaway: true);
            appJob.AssignCurrentProcess();
        }

        var forwardArgs = noBrowser ? new[] { "--no-browser" } : Array.Empty<string>();
        DetachedProcessLauncher.StartDetached(fullTarget, forwardArgs, parentDir);
        return true;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Replaced '{fullTarget}' but could not launch it ({ex.Message}); continuing from current binary.");
        return false;
    }
}

static SingleInstance AcquireSingleInstance(InstanceIdentity identity, bool retryForRestart)
{
    var instance = SingleInstance.Acquire(identity);
    if (instance.IsPrimary || !retryForRestart)
    {
        return instance;
    }

    var deadline = Environment.TickCount64 + 10_000;
    while (!instance.IsPrimary && Environment.TickCount64 < deadline)
    {
        instance.Dispose();
        Thread.Sleep(100);
        instance = SingleInstance.Acquire(identity);
    }

    return instance;
}
