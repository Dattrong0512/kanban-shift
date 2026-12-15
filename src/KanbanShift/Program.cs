// kanban-shift.exe — composition root and startup sequence (plan §19, SPEC §15):
// single instance → app data dir → app Job Object → build host → migrations + process recovery → Kestrel 127.0.0.1 → browser.
using System.Net;
using System.Net.Sockets;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;

var noBrowser = args.Contains("--no-browser");
var identity = new InstanceIdentity();

using var instance = SingleInstance.Acquire(identity);
if (!instance.IsPrimary)
{
    // Second launch: ask the running instance to open a new tab, then exit (D12).
    var ok = await InstancePipeClient.SendOpenBrowserAsync(identity, TimeSpan.FromSeconds(5));
    Console.WriteLine(ok ? "KanbanShift is already running — opened a new browser tab." : "KanbanShift is already running but did not respond.");
    return ok ? 0 : 1;
}

var paths = AppPaths.Default();
paths.EnsureCreated();

// D9: put ourselves in an app-level job first, so every child/grandchild dies with us.
using var appJob = new JobObject();
appJob.AssignCurrentProcess();

var config = AppConfig.Load(paths.ConfigFile);
var port = PortIsFree(config.PreferredPort) ? config.PreferredPort : 0;

await using var app = KanbanShiftHost.Build(new KanbanShiftHostOptions(paths, port, identity), args);
await KanbanShiftHost.InitializeAsync(app);
await app.StartAsync();

var endpoint = app.Services.GetRequiredService<LocalEndpoint>();
Console.WriteLine($"KanbanShift {AppInfo.Version} listening on {endpoint.Origin}  (data: {paths.Root})");
if (!noBrowser) app.Services.GetRequiredService<BrowserLauncher>().OpenNewSession();
else Console.WriteLine("Browser not opened (--no-browser). Launch kanban-shift.exe again to open a tab.");

await app.WaitForShutdownAsync();
return 0;

static bool PortIsFree(int port)
{
    if (port is <= 0 or > 65535) return false;
    try
    {
        using var l = new TcpListener(IPAddress.Loopback, port);
        l.Start();
        return true;
    }
    catch (SocketException) { return false; }
}
