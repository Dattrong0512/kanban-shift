using System.Collections.Concurrent;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow;

/// <summary>
/// D7: watches the workspace of every ticket in Testing / Code Review / Done. When files change and the workspace fingerprint
/// no longer equals the last verified one, the ticket gets <see cref="ManualChangesCommand"/> (results invalidated, back to
/// Testing / AwaitingUser). Tests never start by themselves. Agent-owned columns (Implement, …) are not watched: changes there
/// belong to the running step.
/// </summary>
internal sealed class ManualChangeWatcher(SqliteDatabase db, WorkflowEngine engine, ILogger<ManualChangeWatcher> log)
    : IHostedService, IEventHandler, ITicketRemovalHook, IDisposable
{
    internal static TimeSpan Debounce { get; set; } = TimeSpan.FromSeconds(1.5);

    private static readonly HashSet<string> IgnoredSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", ".vs",
    };

    private readonly ConcurrentDictionary<string, Watch> _watches = new(StringComparer.Ordinal);

    /// <summary>D26: Done tickets also watch their repository's refs, so a commit or push made outside the app updates the badge.</summary>
    private readonly ConcurrentDictionary<string, Watch> _refWatches = new(StringComparer.Ordinal);

    private CancellationTokenSource? _startupCts;
    private Task? _startupReconcile;

    private sealed record Watched(string Ticket_Id, string Col, string Workspace_Path);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        List<Watched> rows;
        await using (var c = await db.OpenReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows = [.. await c.QueryAsync<Watched>(new CommandDefinition(
                "SELECT ticket_id, col, workspace_path FROM ticket_workflow WHERE col IN ('testing', 'codeReview', 'done') AND workspace_path IS NOT NULL",
                cancellationToken: cancellationToken)).ConfigureAwait(false)];
        }

        foreach (var row in rows)
        {
            Start(row.Ticket_Id, row.Workspace_Path);
            if (row.Col == "done")
            {
                StartRefs(row.Ticket_Id, row.Workspace_Path);
            }
        }

        if (rows.Count > 0)
        {
            var next = new CancellationTokenSource();
            var previous = Interlocked.Exchange(ref _startupCts, next);
            if (previous is not null)
            {
                await previous.CancelAsync().ConfigureAwait(false);
                previous.Dispose();
            }

            var token = next.Token;
            _startupReconcile = Task.Run(() => ReconcileStartupAsync(rows, token), CancellationToken.None);
        }
    }

    private async Task ReconcileStartupAsync(List<Watched> rows, CancellationToken ct)
    {
        foreach (var row in rows)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            await CheckAsync(row.Ticket_Id).ConfigureAwait(false);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var cts = Interlocked.Exchange(ref _startupCts, null);
        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
            cts.Dispose();
        }

        foreach (var id in _watches.Keys)
        {
            Stop(id);
        }

        foreach (var id in _refWatches.Keys)
        {
            StopRefs(id);
        }

        if (_startupReconcile is { } reconcile)
        {
            try
            {
                await reconcile.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // Shutting down; remaining reconciliation will run on the next startup.
            }
        }
    }

    public void Dispose()
    {
        var cts = Interlocked.Exchange(ref _startupCts, null);
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }

        foreach (var id in _watches.Keys)
        {
            Stop(id);
        }

        foreach (var id in _refWatches.Keys)
        {
            StopRefs(id);
        }
    }

    public bool CanHandle(string eventType) => eventType is WorkflowEvents.Changed or TicketEvents.Removed;

    internal bool IsWatching(string ticketId) => _watches.ContainsKey(ticketId) || _refWatches.ContainsKey(ticketId);

    public Task OnTicketRemovedAsync(string ticketId, CancellationToken ct = default)
    {
        Stop(ticketId);
        StopRefs(ticketId);
        return Task.CompletedTask;
    }

    public async Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        if (envelope.TicketId is not { } ticketId)
        {
            return;
        }

        if (envelope.Type == TicketEvents.Removed)
        {
            Stop(ticketId);
            StopRefs(ticketId);
            return;
        }

        var row = await engine.ReadRowAsync(ticketId, ct).ConfigureAwait(false);
        if (row is { Workspace_Path: { } path, Col: "testing" or "codeReview" or "done" })
        {
            Start(ticketId, path);
            if (row.Col == "done")
            {
                StartRefs(ticketId, path);
                await RefreshDeliveryAsync(ticketId).ConfigureAwait(false);
            }
            else
            {
                StopRefs(ticketId);
            }
        }
        else
        {
            Stop(ticketId);
            StopRefs(ticketId);
        }
    }

    private void Start(string ticketId, string path)
    {
        if (_watches.TryGetValue(ticketId, out var existing))
        {
            if (string.Equals(existing.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Stop(ticketId);
        }

        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            var watch = new Watch(path, watcher, () => _ = CheckAsync(ticketId));
            watcher.Changed += (_, e) => OnChange(watch, e.FullPath);
            watcher.Created += (_, e) => OnChange(watch, e.FullPath);
            watcher.Deleted += (_, e) => OnChange(watch, e.FullPath);
            watcher.Renamed += (_, e) =>
            {
                if (!IsIgnoredWorkspaceChange(watch.Path, e.FullPath) || !IsIgnoredWorkspaceChange(watch.Path, e.OldFullPath))
                {
                    watch.Trigger();
                }
            };
            watcher.Error += (_, _) => watch.Trigger();
            watcher.EnableRaisingEvents = true;
            if (!_watches.TryAdd(ticketId, watch))
            {
                watch.Dispose();
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Cannot watch the workspace of ticket {Ticket}: {Type}", ticketId, ex.GetType().Name);
        }
    }

    private void Stop(string ticketId)
    {
        if (_watches.TryRemove(ticketId, out var watch))
        {
            watch.Dispose();
        }
    }

    private void StartRefs(string ticketId, string workspace)
    {
        if (GitCommonDir(workspace) is not { } gitDir)
        {
            return;
        }

        if (_refWatches.TryGetValue(ticketId, out var existing))
        {
            if (string.Equals(existing.Path, gitDir, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            StopRefs(ticketId);
        }

        try
        {
            var watcher = new FileSystemWatcher(gitDir)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 16 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
            };
            var watch = new Watch(gitDir, watcher, () => _ = RefreshDeliveryAsync(ticketId));
            watcher.Changed += (_, e) => OnRefChange(watch, gitDir, e.FullPath);
            watcher.Created += (_, e) => OnRefChange(watch, gitDir, e.FullPath);
            watcher.Deleted += (_, e) => OnRefChange(watch, gitDir, e.FullPath);
            watcher.Renamed += (_, e) => OnRefChange(watch, gitDir, e.FullPath);
            watcher.Error += (_, _) => watch.Trigger();
            watcher.EnableRaisingEvents = true;
            if (!_refWatches.TryAdd(ticketId, watch))
            {
                watch.Dispose();
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Cannot watch the Git refs of ticket {Ticket}: {Type}", ticketId, ex.GetType().Name);
        }
    }

    private void StopRefs(string ticketId)
    {
        if (_refWatches.TryRemove(ticketId, out var watch))
        {
            watch.Dispose();
        }
    }

    /// <summary>Only ref updates matter (commit, push, fetch, branch switch); objects and lock files do not.</summary>
    internal static bool IsRefChange(string gitDir, string fullPath)
    {
        var relative = System.IO.Path.GetRelativePath(gitDir, fullPath).Replace('/', '\\');
        if (relative.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) || TeamGitNames.IsInternalPath(relative))
        {
            return false;
        }

        return relative.StartsWith(@"refs\", StringComparison.OrdinalIgnoreCase)
               || relative.Equals("packed-refs", StringComparison.OrdinalIgnoreCase)
               || relative.Equals("HEAD", StringComparison.OrdinalIgnoreCase)
               || (relative.StartsWith(@"worktrees\", StringComparison.OrdinalIgnoreCase) && relative.EndsWith(@"\HEAD", StringComparison.OrdinalIgnoreCase));
    }

    private static void OnRefChange(Watch watch, string gitDir, string fullPath)
    {
        if (IsRefChange(gitDir, fullPath))
        {
            watch.Trigger();
        }
    }

    /// <summary>
    /// The repository's common Git directory: <c>.git</c> itself, or for a linked worktree (a <c>.git</c> file with
    /// <c>gitdir:</c>) the main repository's <c>.git</c>, where branch and remote refs live.
    /// </summary>
    internal static string? GitCommonDir(string workspace)
    {
        try
        {
            var dotGit = System.IO.Path.Combine(workspace, ".git");
            if (Directory.Exists(dotGit))
            {
                return System.IO.Path.GetFullPath(dotGit);
            }

            if (!File.Exists(dotGit))
            {
                return null;
            }

            var line = File.ReadLines(dotGit).FirstOrDefault(l => l.StartsWith("gitdir:", StringComparison.Ordinal));
            if (line is null)
            {
                return null;
            }

            var gitDir = System.IO.Path.GetFullPath(System.IO.Path.Combine(workspace, line["gitdir:".Length..].Trim()));
            var commonFile = System.IO.Path.Combine(gitDir, "commondir");
            var common = File.Exists(commonFile)
                ? System.IO.Path.GetFullPath(System.IO.Path.Combine(gitDir, File.ReadAllText(commonFile).Trim()))
                : gitDir;
            return Directory.Exists(common) ? common : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal static bool IsIgnoredWorkspaceChange(string workspaceRoot, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return true;
        }

        string relative;
        try
        {
            relative = Path.GetRelativePath(workspaceRoot, fullPath);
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

        foreach (var segment in relative.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (IgnoredSegments.Contains(segment))
            {
                return true;
            }
        }

        return false;
    }

    private static void OnChange(Watch watch, string fullPath)
    {
        if (IsIgnoredWorkspaceChange(watch.Path, fullPath))
        {
            return;
        }

        watch.Trigger();
    }

    /// <summary>Compares the current fingerprint with the last verified one; ignored files and mtime-only changes do not count (D6).</summary>
    private async Task CheckAsync(string ticketId)
    {
        try
        {
            await engine.CheckManualChangesAsync(ticketId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogWarning(ex, "Manual change check failed for ticket {Ticket}.", ticketId);
        }

        await RefreshDeliveryAsync(ticketId).ConfigureAwait(false);
    }

    /// <summary>D26: keeps the Uncommitted / Committed / Pushed badge of a Done card current. Information only.</summary>
    private async Task RefreshDeliveryAsync(string ticketId)
    {
        try
        {
            await engine.RefreshDeliveryAsync(ticketId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogDebug("Delivery status check failed for ticket {Ticket}: {Type}", ticketId, ex.GetType().Name);
        }
    }

    private sealed class Watch(string path, FileSystemWatcher watcher, Action fire) : IDisposable
    {
        private readonly Timer _timer = new(_ => fire(), null, Timeout.Infinite, Timeout.Infinite);

        public string Path { get; } = path;

        public void Trigger() => _timer.Change(Debounce, Timeout.InfiniteTimeSpan);

        public void Dispose()
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
            _timer.Dispose();
        }
    }
}
