// kanban-shift.exe — CLI entry, composition root and startup sequence (D9, D12, D31):
// parse CLI → single instance → app data dir → app Job Object → build host → migrations + process recovery
// → Kestrel 127.0.0.1 → browser.
using System.Net;
using System.Net.Sockets;
using System.Text;
using KanbanShift;
using KanbanShift.Cli;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Infrastructure.Windows;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

try
{
    Console.OutputEncoding = Encoding.UTF8;
}
catch (IOException)
{
    // No console attached (e.g. started without a terminal).
}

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
    case CliCommand.Update:
        return await CliCommands.UpdateAsync(Console.Out);
}

using var instance = SingleInstance.Acquire(identity);
if (!instance.IsPrimary)
{
    // Already running: ask it to open a new tab (and suggest the folder, if one was given), then exit (D12).
    var ok = await InstancePipeClient.SendOpenBrowserAsync(identity, TimeSpan.FromSeconds(5), cli.ProjectPath);
    Console.WriteLine(ok ? "KanbanShift is already running — opened a new browser tab. (Right-click the tray icon -> Exit or run 'kanban-shift stop' to stop it.)" : "KanbanShift is already running but did not respond.");
    return ok ? CliCommands.ExitOk : CliCommands.ExitProblem;
}

var paths = AppPaths.Default();

// D9: put ourselves in an app-level job first, so every child/grandchild dies with us.
// Deliberately never disposed: closing the handle (KILL_ON_JOB_CLOSE) would kill this process before Main returns
// its exit code. Windows closes it when the process exits, which still kills every child.
var appJob = new JobObject();
appJob.AssignCurrentProcess();

WebApplication? app = null;
try
{
    paths.EnsureCreated();
    var config = AppConfig.Load(paths.ConfigFile);
    var port = PortIsFree(config.PreferredPort) ? config.PreferredPort : 0;
    var launch = new LaunchContext();
    launch.SuggestProject(cli.ProjectPath);

    app = KanbanShiftHost.Build(new KanbanShiftHostOptions(paths, port, identity, Modules: AppModules.All(), Launch: launch), args);
    await KanbanShiftHost.InitializeAsync(app);
    await app.StartAsync();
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
var trayLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("KanbanShift.Tray");
Console.WriteLine($"KanbanShift {AppInfo.Version} listening on {endpoint.Origin}  (data: {paths.Root})");
Console.WriteLine("Stop with Ctrl+C, the tray icon (Exit), or `kanban-shift stop`.");
using var tray = !cli.NoBrowser
    ? SystemTrayIcon.TryStart(
        AppInfo.Version,
        endpoint.Origin,
        onOpenBrowser: () => browserLauncher.OpenNewSession(),
        onExit: () => app.Lifetime.StopApplication(),
        logger: trayLogger)
    : null;
if (!cli.NoBrowser)
{
    browserLauncher.OpenNewSession();
    DesktopShortcut.EnsureForCurrentUser();
}
else
{
    Console.WriteLine("Browser not opened (--no-browser). Run kanban-shift again to open a tab.");
}

await app.WaitForShutdownAsync();
GC.KeepAlive(appJob);
return CliCommands.ExitOk;

static bool PortIsFree(int port)
{
    if (port is <= 0 or > 65535)
    {
        return false;
    }

    try
    {
        using var l = new TcpListener(IPAddress.Loopback, port);
        l.Start();
        return true;
    }
    catch (SocketException)
    {
        return false;
    }
}
