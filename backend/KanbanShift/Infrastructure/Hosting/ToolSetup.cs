using KanbanShift.Infrastructure.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Infrastructure.Hosting;

/// <summary>A program that KanbanShift keeps in its own folder. A module registers one for each program that it needs.</summary>
public interface ITool
{
    string Name { get; }

    /// <summary>True when a usable copy is on this computer, also one that the user installed.</summary>
    bool IsInstalled { get; }

    /// <summary>Downloads the pinned version. Throws when that is not possible now.</summary>
    Task InstallAsync(CancellationToken ct);
}

/// <summary>
/// Installs what the installer did not bring right after the first start, so nobody waits for a download in the middle of a ticket.
/// The app is usable meanwhile. A tool that could not be installed is installed when a feature needs it.
/// </summary>
internal sealed class ToolSetup(IEnumerable<ITool> tools, AppPaths paths, IHostApplicationLifetime lifetime, ILoggerFactory logs) : BackgroundService
{
    private readonly ILogger _events = logs.CreateLogger(ConsoleEventsProvider.Category);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = lifetime.ApplicationStarted.Register(started.SetResult);
        await started.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
        await Task.WhenAll(tools.Select(tool => InstallAsync(tool, stoppingToken))).ConfigureAwait(false);
    }

    internal async Task InstallAsync(ITool tool, CancellationToken ct)
    {
        if (tool.IsInstalled)
        {
            return;
        }

        _events.LogInformation("Installing {Tool} in {Folder}", tool.Name, paths.Tools);
        try
        {
            await tool.InstallAsync(ct).ConfigureAwait(false);
            _events.LogInformation("{Tool} is ready", tool.Name);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Offline, no Node.js or a full disk. The reason is shown again where the user needs the tool.
            _events.LogWarning("{Tool} is not installed yet: {Reason}", tool.Name, ex.Message);
        }
    }
}
