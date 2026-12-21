using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Realtime;
using KanbanShift.Modules.Projects.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Git;

/// <summary>
/// Watches each project's main working tree and any open ticket worktrees, pushing realtime-only
/// <c>GitChanged</c> events (with <c>workspaceId</c>) using a 500 ms quiet debounce and 2 000 ms max-wait throttle.
/// Invalidates <see cref="WorkspaceGitCache"/> immediately on change. Never computes fingerprints (D6).
/// </summary>
internal sealed class RepoWatcher : BackgroundService, IEventHandler
{
    public const string ChangedEvent = "GitChanged";
    public const string TicketDiffStatsChangedEvent = "TicketDiffStatsChanged";

    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan DefaultMaxWait = TimeSpan.FromMilliseconds(2000);

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules",
        ".vs",
        "bin",
        "obj",
        "dist",
        ".artifacts",
        "target",
        ".next",
    };

    private readonly IProjectsFacade _projects;
    private readonly RealtimeBatcher _realtime;
    private readonly WorkspaceGitCache _cache;
    private readonly TimeProvider _time;
    private readonly ILogger<RepoWatcher> _logger;
    private readonly TimeSpan _debounce;
    private readonly TimeSpan _maxWait;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, PathWatch> _watchesByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IDisposable> _projectHandles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _diffStatsCtsByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _shutdownCts = new();
    private long _nextTokenId;
    private bool _disposed;

    [ActivatorUtilitiesConstructor]
    public RepoWatcher(
        IProjectsFacade projects,
        RealtimeBatcher realtime,
        WorkspaceGitCache cache,
        TimeProvider time,
        ILogger<RepoWatcher> logger)
        : this(projects, realtime, cache, time, logger, DefaultDebounce, DefaultMaxWait)
    {
    }

    internal RepoWatcher(
        IProjectsFacade projects,
        RealtimeBatcher realtime,
        WorkspaceGitCache cache,
        TimeProvider time,
        ILogger<RepoWatcher> logger,
        TimeSpan debounce,
        TimeSpan maxWait)
    {
        _projects = projects;
        _realtime = realtime;
        _cache = cache;
        _time = time;
        _logger = logger;
        _debounce = debounce;
        _maxWait = maxWait;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (var project in await _projects.ListAsync(stoppingToken).ConfigureAwait(false))
        {
            StartProject(project.Id, project.RepoPath);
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
            StopProject(envelope.ProjectId);
            return;
        }

        var project = await _projects.GetAsync(envelope.ProjectId, ct).ConfigureAwait(false);

        if (project is not null)
        {
            StartProject(project.Id, project.RepoPath);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _shutdownCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        CleanupWatches(markDisposed: false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    public override void Dispose()
    {
        try
        {
            _shutdownCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        CleanupWatches(markDisposed: true);
        _shutdownCts.Dispose();
        base.Dispose();
    }

    private void CleanupWatches(bool markDisposed)
    {
        List<PathWatch> toDispose;
        List<IDisposable> handles;
        List<CancellationTokenSource> diffCtsList;

        lock (_lock)
        {
            if (markDisposed)
            {
                _disposed = true;
            }

            handles = [.. _projectHandles.Values];
            _projectHandles.Clear();
            toDispose = [.. _watchesByPath.Values];
            _watchesByPath.Clear();
            diffCtsList = [.. _diffStatsCtsByPath.Values];
            _diffStatsCtsByPath.Clear();
        }

        foreach (var cts in diffCtsList)
        {
            CancelQuietly(cts);
        }

        foreach (var handle in handles)
        {
            handle.Dispose();
        }

        foreach (var watch in toDispose)
        {
            watch.Dispose();
        }
    }

    /// <summary>
    /// Starts watching a main repo or ticket worktree directory and emits <c>GitChanged</c> with
    /// <paramref name="workspaceId"/>. Dispose the returned handle to release the watch.
    /// </summary>
    public IDisposable WatchWorkspace(string projectId, string workspaceId, string path)
    {
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrWhiteSpace(path))
        {
            return NoopDisposable.Instance;
        }

        string normalizedPath;

        try
        {
            normalizedPath = WorkspaceGitCache.NormalizeKey(path);
        }
        catch (ArgumentException)
        {
            return NoopDisposable.Instance;
        }

        if (!Directory.Exists(normalizedPath))
        {
            return NoopDisposable.Instance;
        }

        var tokenId = Interlocked.Increment(ref _nextTokenId);
        var binding = new WorkspaceBinding(tokenId, projectId, workspaceId);

        lock (_lock)
        {
            if (_disposed)
            {
                return NoopDisposable.Instance;
            }

            if (!_watchesByPath.TryGetValue(normalizedPath, out var watch))
            {
                watch = TryCreateWatch(normalizedPath);

                if (watch is null)
                {
                    return NoopDisposable.Instance;
                }

                _watchesByPath[normalizedPath] = watch;
            }

            watch.Bindings.Add(binding);
        }

        return new WatchRegistration(this, normalizedPath, tokenId);
    }

    public void UnwatchWorkspace(string projectId, string workspaceId)
    {
        List<PathWatch>? toDispose = null;

        lock (_lock)
        {
            foreach (var (path, watch) in _watchesByPath.ToList())
            {
                watch.Bindings.RemoveAll(b =>
                    string.Equals(b.ProjectId, projectId, StringComparison.Ordinal)
                    && string.Equals(b.WorkspaceId, workspaceId, StringComparison.Ordinal));

                if (watch.Bindings.Count == 0)
                {
                    _watchesByPath.Remove(path);
                    toDispose ??= [];
                    toDispose.Add(watch);
                }
            }
        }

        if (toDispose is not null)
        {
            foreach (var watch in toDispose)
            {
                watch.Dispose();
            }
        }
    }

    public void UnwatchPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string normalizedPath;

        try
        {
            normalizedPath = WorkspaceGitCache.NormalizeKey(path);
        }
        catch (ArgumentException)
        {
            return;
        }

        PathWatch? removed;

        lock (_lock)
        {
            if (!_watchesByPath.Remove(normalizedPath, out removed))
            {
                return;
            }
        }

        removed.Dispose();
    }

    internal bool IsWatchingWorkspace(string projectId, string workspaceId)
    {
        lock (_lock)
        {
            return _watchesByPath.Values.Any(w =>
                w.Bindings.Any(b =>
                    string.Equals(b.ProjectId, projectId, StringComparison.Ordinal)
                    && string.Equals(b.WorkspaceId, workspaceId, StringComparison.Ordinal)));
        }
    }

    internal void NotifyChangeForTest(string workspacePath, string fullPath)
    {
        var normalized = WorkspaceGitCache.NormalizeKey(workspacePath);
        PathWatch? watch;

        lock (_lock)
        {
            _watchesByPath.TryGetValue(normalized, out watch);
        }

        if (watch is not null)
        {
            OnChange(watch, fullPath);
        }
    }

    internal void NotifyGitDirChangeForTest(string workspacePath, string fullPath)
    {
        var normalized = WorkspaceGitCache.NormalizeKey(workspacePath);
        PathWatch? watch;

        lock (_lock)
        {
            _watchesByPath.TryGetValue(normalized, out watch);
        }

        if (watch is not null)
        {
            OnGitDirChange(watch, fullPath);
        }
    }

    internal bool HasGitDirWatcherForTest(string workspacePath)
    {
        var normalized = WorkspaceGitCache.NormalizeKey(workspacePath);

        lock (_lock)
        {
            return _watchesByPath.TryGetValue(normalized, out var watch) && watch.HasGitDirWatcher;
        }
    }

    internal static bool IsRelevantGitDirFile(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        var name = Path.GetFileName(fullPath);

        if (string.IsNullOrEmpty(name)
            || name.Contains("ks-fp-", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var parentDir = Path.GetDirectoryName(fullPath);
        var parentName = string.IsNullOrEmpty(parentDir) ? string.Empty : Path.GetFileName(parentDir);
        var grandParentDir = string.IsNullOrEmpty(parentDir) ? null : Path.GetDirectoryName(parentDir);
        var grandParentName = string.IsNullOrEmpty(grandParentDir) ? string.Empty : Path.GetFileName(grandParentDir);

        if (parentName.Equals("objects", StringComparison.OrdinalIgnoreCase)
            || grandParentName.Equals("objects", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (parentName.Equals("logs", StringComparison.OrdinalIgnoreCase))
        {
            return name.Equals("HEAD", StringComparison.OrdinalIgnoreCase);
        }

        return IsRelevantRootGitDirFileName(name);
    }

    internal static bool IsRelevantGitDirFile(string? gitDir, string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(gitDir))
        {
            return IsRelevantGitDirFile(fullPath);
        }

        string relative;

        try
        {
            relative = Path.GetRelativePath(gitDir, fullPath);
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (Path.IsPathRooted(relative)
            || relative == ".."
            || relative.StartsWith(@"..\", StringComparison.Ordinal)
            || relative.StartsWith("../", StringComparison.Ordinal))
        {
            return false;
        }

        var segments = relative.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length == 0 || segments[0].Equals("objects", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (var segment in segments)
        {
            if (segment.Contains("ks-fp-", StringComparison.OrdinalIgnoreCase)
                || segment.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (segments.Length == 1)
        {
            return IsRelevantRootGitDirFileName(segments[0]);
        }

        if (segments.Length == 2)
        {
            return segments[0].Equals("logs", StringComparison.OrdinalIgnoreCase)
                && segments[1].Equals("HEAD", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool IsRelevantRootGitDirFileName(string name) =>
        name.Equals("HEAD", StringComparison.OrdinalIgnoreCase)
        || name.Equals("index", StringComparison.OrdinalIgnoreCase)
        || name.Equals("ORIG_HEAD", StringComparison.OrdinalIgnoreCase)
        || name.Equals("MERGE_HEAD", StringComparison.OrdinalIgnoreCase)
        || name.Equals("REBASE_HEAD", StringComparison.OrdinalIgnoreCase);

    private static bool IsPathInsideRoot(string rootPath, string candidatePath)
    {
        var normalizedRoot = WorkspaceGitCache.NormalizeKey(rootPath);
        var normalizedCandidate = WorkspaceGitCache.NormalizeKey(candidatePath);

        if (string.Equals(normalizedRoot, normalizedCandidate, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var rootWithSep = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsIgnoredPath(string rootPath, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return true;
        }

        string relative;

        try
        {
            relative = Path.GetRelativePath(rootPath, fullPath);
        }
        catch (ArgumentException)
        {
            return true;
        }

        if (Path.IsPathRooted(relative)
            || relative == ".."
            || relative.StartsWith(@"..\", StringComparison.Ordinal)
            || relative.StartsWith("../", StringComparison.Ordinal))
        {
            return true;
        }

        var segments = relative.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length == 0)
        {
            return false;
        }

        if (segments[0].Equals(".git", StringComparison.OrdinalIgnoreCase))
        {
            if (segments.Length == 1)
            {
                return true;
            }

            if (segments[1].Equals("objects", StringComparison.OrdinalIgnoreCase)
                || segments[1].Equals("logs", StringComparison.OrdinalIgnoreCase)
                || segments[1].Equals("lfs", StringComparison.OrdinalIgnoreCase)
                || segments[1].Equals("rr-cache", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            foreach (var segment in segments)
            {
                if (segment.Contains("ks-fp-", StringComparison.OrdinalIgnoreCase)
                    || segment.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        foreach (var segment in segments)
        {
            if (IgnoredDirectories.Contains(segment))
            {
                return true;
            }
        }

        return false;
    }

    private void StartProject(string projectId, string repoPath)
    {
        lock (_lock)
        {
            if (_projectHandles.ContainsKey(projectId))
            {
                return;
            }
        }

        var handle = WatchWorkspace(projectId, projectId, repoPath);

        if (ReferenceEquals(handle, NoopDisposable.Instance))
        {
            return;
        }

        lock (_lock)
        {
            if (_disposed || !_projectHandles.TryAdd(projectId, handle))
            {
                handle.Dispose();
            }
        }
    }

    private void StopProject(string projectId)
    {
        IDisposable? projectHandle = null;
        List<PathWatch>? toDispose = null;

        lock (_lock)
        {
            _projectHandles.Remove(projectId, out projectHandle);

            foreach (var (path, watch) in _watchesByPath.ToList())
            {
                watch.Bindings.RemoveAll(b => string.Equals(b.ProjectId, projectId, StringComparison.Ordinal));

                if (watch.Bindings.Count == 0)
                {
                    _watchesByPath.Remove(path);
                    toDispose ??= [];
                    toDispose.Add(watch);
                }
            }
        }

        projectHandle?.Dispose();

        if (toDispose is not null)
        {
            foreach (var watch in toDispose)
            {
                watch.Dispose();
            }
        }
    }

    private void ReleaseToken(string normalizedPath, long tokenId)
    {
        PathWatch? toDispose = null;

        lock (_lock)
        {
            if (!_watchesByPath.TryGetValue(normalizedPath, out var watch))
            {
                return;
            }

            watch.Bindings.RemoveAll(b => b.TokenId == tokenId);

            if (watch.Bindings.Count == 0)
            {
                _watchesByPath.Remove(normalizedPath);
                toDispose = watch;
            }
        }

        toDispose?.Dispose();
    }

    private PathWatch? TryCreateWatch(string normalizedPath)
    {
        FileSystemWatcher? watcher = null;
        PathWatch? watch = null;

        try
        {
            watcher = new FileSystemWatcher(normalizedPath)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };

            watch = new PathWatch(normalizedPath, watcher, _time, _debounce, _maxWait, paths => Publish(watch!, paths));
            watcher.Changed += (_, e) =>
            {
                // Ignore directory-only Changed metadata notifications (NTFS/Windows fires these on reads);
                // file edits, creates, deletes, and renames all deliver their own file-level events.
                if (!Directory.Exists(e.FullPath))
                {
                    OnChange(watch, e.FullPath);
                }
            };
            watcher.Created += (_, e) => OnChange(watch, e.FullPath);
            watcher.Deleted += (_, e) => OnChange(watch, e.FullPath);
            watcher.Renamed += (_, e) =>
            {
                if (!IsIgnoredPath(watch.RootPath, e.FullPath) || !IsIgnoredPath(watch.RootPath, e.OldFullPath))
                {
                    _cache.Invalidate(watch.RootPath);
                    watch.Trigger();
                }
            };
            watcher.Error += (_, _) =>
            {
                // Buffer overflow: invalidate cached state and force a refresh.
                _cache.Invalidate(watch.RootPath);
                watch.Trigger();
            };

            watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            if (watch is not null)
            {
                watch.Dispose();
            }
            else
            {
                watcher?.Dispose();
            }

            _logger.LogWarning("Cannot watch workspace {Path}: {Error}", normalizedPath, ex.Message);
            return null;
        }

        if (WorkspaceGitCache.TryResolveGitDirs(normalizedPath, out var gitDir, out _)
            && !IsPathInsideRoot(normalizedPath, gitDir)
            && Directory.Exists(gitDir))
        {
            TryAttachGitDirWatcher(watch, gitDir);
        }

        return watch;
    }

    private void TryAttachGitDirWatcher(PathWatch watch, string gitDir)
    {
        FileSystemWatcher? gitDirWatcher = null;

        try
        {
            gitDirWatcher = new FileSystemWatcher(gitDir)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 16 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };

            gitDirWatcher.Changed += (_, e) =>
            {
                if (!Directory.Exists(e.FullPath))
                {
                    OnGitDirChange(watch, e.FullPath);
                }
            };
            gitDirWatcher.Created += (_, e) => OnGitDirChange(watch, e.FullPath);
            gitDirWatcher.Deleted += (_, e) => OnGitDirChange(watch, e.FullPath);
            gitDirWatcher.Renamed += (_, e) =>
            {
                if (IsRelevantGitDirFile(watch.GitDirPath, e.FullPath) || IsRelevantGitDirFile(watch.GitDirPath, e.OldFullPath))
                {
                    _cache.Invalidate(watch.RootPath);
                    watch.Trigger();
                }
            };
            gitDirWatcher.Error += (_, _) =>
            {
                _cache.Invalidate(watch.RootPath);
                watch.Trigger();
            };

            watch.AttachGitDirWatcher(gitDir, gitDirWatcher);
            gitDirWatcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            watch.DetachGitDirWatcher();
            gitDirWatcher?.Dispose();
            _logger.LogWarning("Cannot watch worktree gitDir {GitDir}: {Error}", gitDir, ex.Message);
        }
    }

    private void OnGitDirChange(PathWatch watch, string fullPath)
    {
        if (!IsRelevantGitDirFile(watch.GitDirPath, fullPath))
        {
            return;
        }

        _cache.Invalidate(watch.RootPath);
        watch.Trigger();
    }

    private void OnChange(PathWatch watch, string fullPath)
    {
        if (IsIgnoredPath(watch.RootPath, fullPath))
        {
            return;
        }

        _cache.Invalidate(watch.RootPath);
        var relativePath = Path.GetRelativePath(watch.RootPath, fullPath).Replace('\\', '/');
        var name = Path.GetFileName(relativePath);
        var affectsAllFiles = relativePath.Equals(".git", StringComparison.OrdinalIgnoreCase)
            || relativePath.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)
            || name.Equals(".gitattributes", StringComparison.OrdinalIgnoreCase)
            || name.Equals(".gitignore", StringComparison.OrdinalIgnoreCase);
        watch.Trigger(affectsAllFiles ? null : relativePath);
    }

    private void Publish(PathWatch watch, string[]? paths)
    {
        List<(string ProjectId, string WorkspaceId)> targets;

        lock (_lock)
        {
            if (watch.Bindings.Count == 0)
            {
                return;
            }

            targets = watch.Bindings
                .Select(b => (b.ProjectId, b.WorkspaceId))
                .Distinct()
                .ToList();
        }

        foreach (var (projectId, workspaceId) in targets)
        {
            var isTicketWorkspace = !string.Equals(workspaceId, projectId, StringComparison.Ordinal);

            if (isTicketWorkspace)
            {
                var ticketId = workspaceId;
                _realtime.EnqueueTicketOnly(EventEnvelope.Create(
                    ChangedEvent,
                    new
                    {
                        projectId,
                        workspaceId,
                        ticketId,
                        paths,
                    },
                    projectId: projectId,
                    ticketId: ticketId));
            }
            else
            {
                _realtime.Enqueue(EventEnvelope.Create(
                    ChangedEvent,
                    new
                    {
                        projectId,
                        workspaceId,
                        paths,
                    },
                    projectId: projectId));
            }
        }

        var ticketTargets = targets
            .Where(t => !string.Equals(t.WorkspaceId, t.ProjectId, StringComparison.Ordinal))
            .ToList();

        if (ticketTargets.Count > 0 && WorkspaceGitCache.TryResolveGitDirs(watch.RootPath, out _, out _))
        {
            ScheduleTicketDiffStatsPublish(watch.RootPath, ticketTargets);
        }
    }

    private void ScheduleTicketDiffStatsPublish(string rootPath, List<(string ProjectId, string WorkspaceId)> ticketTargets)
    {
        if (_shutdownCts.IsCancellationRequested)
        {
            return;
        }

        CancellationTokenSource nextCts;
        CancellationTokenSource? previousCts;

        lock (_lock)
        {
            if (_disposed || _shutdownCts.IsCancellationRequested)
            {
                return;
            }

            _diffStatsCtsByPath.TryGetValue(rootPath, out previousCts);
            nextCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            _diffStatsCtsByPath[rootPath] = nextCts;
        }

        if (previousCts is not null)
        {
            CancelQuietly(previousCts);
        }

        _ = Task.Run(() => ComputeAndPublishTicketDiffStatsAsync(rootPath, ticketTargets, nextCts), CancellationToken.None);
    }

    private async Task ComputeAndPublishTicketDiffStatsAsync(
        string rootPath,
        List<(string ProjectId, string WorkspaceId)> ticketTargets,
        CancellationTokenSource cts)
    {
        try
        {
            var stats = await GitDiffService.ComputeLightweightDiffStatsAsync(rootPath, cts.Token).ConfigureAwait(false);
            if (stats is null || cts.IsCancellationRequested)
            {
                return;
            }

            foreach (var (projectId, ticketId) in ticketTargets)
            {
                _realtime.Enqueue(EventEnvelope.Create(
                    TicketDiffStatsChangedEvent,
                    new
                    {
                        projectId,
                        ticketId,
                        filesChanged = stats.FilesChanged,
                        linesAdded = stats.LinesAdded,
                        linesRemoved = stats.LinesRemoved,
                    },
                    projectId: projectId,
                    ticketId: ticketId));
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer change or host shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Lightweight diff stats calculation failed for {Path}.", rootPath);
        }
        finally
        {
            lock (_lock)
            {
                if (_diffStatsCtsByPath.TryGetValue(rootPath, out var current) && ReferenceEquals(current, cts))
                {
                    _diffStatsCtsByPath.Remove(rootPath);
                }
            }

            cts.Dispose();
        }
    }

    private static void CancelQuietly(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Worker already completed and disposed the CTS.
        }
    }

    private sealed record WorkspaceBinding(long TokenId, string ProjectId, string WorkspaceId);

    private sealed class WatchRegistration(RepoWatcher owner, string normalizedPath, long tokenId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.ReleaseToken(normalizedPath, tokenId);
            }
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();

        public void Dispose()
        {
        }
    }

    private sealed class PathWatch : IDisposable
    {
        private readonly FileSystemWatcher _watcher;
        private FileSystemWatcher? _gitDirWatcher;
        private readonly TimeProvider _time;
        private readonly TimeSpan _debounce;
        private readonly TimeSpan _maxWait;
        private const int MaxPathsPerBatch = 64;
        private readonly Action<string[]?> _fire;
        private readonly HashSet<string> _changedPaths = new(StringComparer.OrdinalIgnoreCase);
        private bool _invalidateAll;
        private readonly ITimer _timer;
        private readonly Lock _gate = new();
        private bool _pending;
        private long _batchStartedAt;
        private bool _disposed;

        public PathWatch(
            string rootPath,
            FileSystemWatcher watcher,
            TimeProvider time,
            TimeSpan debounce,
            TimeSpan maxWait,
            Action<string[]?> fire)
        {
            RootPath = rootPath;
            _watcher = watcher;
            _time = time;
            _debounce = debounce;
            _maxWait = maxWait;
            _fire = fire;
            _timer = time.CreateTimer(static state => ((PathWatch)state!).OnTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public string RootPath { get; }

        public string? GitDirPath { get; private set; }

        public bool HasGitDirWatcher => _gitDirWatcher is not null;

        public void AttachGitDirWatcher(string gitDirPath, FileSystemWatcher gitDirWatcher)
        {
            GitDirPath = gitDirPath;
            _gitDirWatcher = gitDirWatcher;
        }

        public void DetachGitDirWatcher()
        {
            GitDirPath = null;
            _gitDirWatcher = null;
        }

        public List<WorkspaceBinding> Bindings { get; } = [];

        public void Trigger(string? path = null)
        {
            var fireNow = false;
            string[]? paths = null;

            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                if (path is null || (!_invalidateAll && _changedPaths.Add(path) && _changedPaths.Count > MaxPathsPerBatch))
                {
                    _invalidateAll = true;
                    _changedPaths.Clear();
                }

                var now = _time.GetTimestamp();
                if (!_pending)
                {
                    _pending = true;
                    _batchStartedAt = now;
                    _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
                    return;
                }

                var elapsed = _time.GetElapsedTime(_batchStartedAt, now);
                var remainingMaxWait = _maxWait - elapsed;

                if (remainingMaxWait <= TimeSpan.Zero)
                {
                    _pending = false;
                    _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    paths = TakePaths();
                    fireNow = true;
                }
                else
                {
                    var delay = remainingMaxWait < _debounce ? remainingMaxWait : _debounce;
                    _timer.Change(delay, Timeout.InfiniteTimeSpan);
                }
            }

            if (fireNow)
            {
                _fire(paths);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _pending = false;
            }

            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();

            if (_gitDirWatcher is not null)
            {
                _gitDirWatcher.EnableRaisingEvents = false;
                _gitDirWatcher.Dispose();
            }

            _timer.Dispose();
        }

        private string[]? TakePaths()
        {
            var result = _invalidateAll ? null : _changedPaths.ToArray();
            _invalidateAll = false;
            _changedPaths.Clear();
            return result;
        }

        private void OnTimer()
        {
            var shouldFire = false;
            string[]? paths = null;

            lock (_gate)
            {
                if (!_disposed && _pending)
                {
                    _pending = false;
                    paths = TakePaths();
                    shouldFire = true;
                }
            }

            if (shouldFire)
            {
                _fire(paths);
            }
        }
    }
}
