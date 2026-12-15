using System.Collections.Concurrent;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Realtime;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Git;

/// <summary>
/// Watches each project's working tree and pushes a realtime-only <c>GitChanged</c> event (debounced 500 ms) so the UI
/// refreshes status and diff (plan §13). It never computes fingerprints or invalidates results by itself (D6).
/// </summary>
internal sealed class RepoWatcher(IProjectsFacade projects, RealtimeBatcher realtime, ILogger<RepoWatcher> logger)
    : BackgroundService, IEventHandler
{
    public const string ChangedEvent = "GitChanged";
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(500);

    private static readonly string[] IgnoredFragments =
    [
        @"\.git\objects\", @"\.git\logs\", @"\.git\lfs\", @"\node_modules\", "ks-fp-", "index.lock", @"\.vs\",
    ];

    private readonly ConcurrentDictionary<string, Watch> _watches = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (var project in await projects.ListAsync(stoppingToken).ConfigureAwait(false))
        {
            Start(project.Id, project.RepoPath);
        }
    }

    public bool CanHandle(string eventType) => eventType is ProjectEvents.Added or ProjectEvents.Removed;

    public async Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        if (envelope.ProjectId is null)
        {
            return;
        }

        if (envelope.Type == ProjectEvents.Removed)
        {
            Stop(envelope.ProjectId);
            return;
        }

        var project = await projects.GetAsync(envelope.ProjectId, ct).ConfigureAwait(false);

        if (project is not null)
        {
            Start(project.Id, project.RepoPath);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var id in _watches.Keys)
        {
            Stop(id);
        }

        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    private void Start(string projectId, string repoPath)
    {
        if (_watches.ContainsKey(projectId) || !Directory.Exists(repoPath))
        {
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(repoPath)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };

            var watch = new Watch(watcher, () => Publish(projectId));
            watcher.Changed += (_, e) => OnChange(watch, e.FullPath);
            watcher.Created += (_, e) => OnChange(watch, e.FullPath);
            watcher.Deleted += (_, e) => OnChange(watch, e.FullPath);
            watcher.Renamed += (_, e) => OnChange(watch, e.FullPath);
            watcher.Error += (_, _) => watch.Trigger(); // buffer overflow: just refresh everything
            watcher.EnableRaisingEvents = true;

            if (!_watches.TryAdd(projectId, watch))
            {
                watch.Dispose();
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Cannot watch project {ProjectId}: {Error}", projectId, ex.Message);
        }
    }

    private void Stop(string projectId)
    {
        if (_watches.TryRemove(projectId, out var watch))
        {
            watch.Dispose();
        }
    }

    private static void OnChange(Watch watch, string fullPath)
    {
        foreach (var fragment in IgnoredFragments)
        {
            if (fullPath.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        watch.Trigger();
    }

    private void Publish(string projectId) =>
        realtime.Enqueue(EventEnvelope.Create(ChangedEvent, new { projectId }, projectId: projectId));

    private sealed class Watch(FileSystemWatcher watcher, Action fire) : IDisposable
    {
        private readonly Timer _timer = new(_ => fire(), null, Timeout.Infinite, Timeout.Infinite);

        public void Trigger() => _timer.Change(Debounce, Timeout.InfiniteTimeSpan);

        public void Dispose()
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
            _timer.Dispose();
        }
    }
}
