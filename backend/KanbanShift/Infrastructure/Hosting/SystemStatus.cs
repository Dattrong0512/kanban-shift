using System.Diagnostics;
using System.Runtime.InteropServices;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Realtime;
using Microsoft.Extensions.Hosting;

namespace KanbanShift.Infrastructure.Hosting;

public sealed record SystemStatusPayload(string Version, long StartedAt, double WorkingSetMb, int ActiveAgents, int QueueLength);

/// <summary>Pushes a realtime-only SystemStatus heartbeat every 5 s; the UI status bar shows it.</summary>
public sealed class SystemStatusPublisher(RealtimeBatcher batcher, AppInfo info) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            batcher.Enqueue(EventEnvelope.Create("SystemStatus", info.Snapshot()));
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}

public sealed class AppInfo(AppPaths paths)
{
    public static string Version { get; } =
        typeof(AppInfo).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public static string ExecutableName { get; } = OperatingSystem.IsWindows() ? "kanban-shift.exe" : "kanban-shift";

    /// <summary>The file of a release for this computer.</summary>
    public static string ReleaseAsset(string version)
    {
        if (OperatingSystem.IsWindows())
        {
            return $"kanban-shift-{version}-win-x64.exe";
        }

        return $"kanban-shift-{version}-osx-{(RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64")}";
    }

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    public AppPaths Paths => paths;

    public SystemStatusPayload Snapshot()
    {
        using var p = Process.GetCurrentProcess();
        return new SystemStatusPayload(Version, StartedAt.ToUnixTimeMilliseconds(), Math.Round(p.WorkingSet64 / 1048576.0, 1), 0, 0);
    }
}
