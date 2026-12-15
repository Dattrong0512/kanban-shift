using System.Collections.Concurrent;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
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
    : IHostedService, IEventHandler, IDisposable
{
    internal static TimeSpan Debounce { get; set; } = TimeSpan.FromSeconds(1.5);

    private static readonly string[] IgnoredFragments = [@"\.git\", @"\node_modules\", @"\.vs\", "ks-fp-", "index.lock"];

    private readonly ConcurrentDictionary<string, Watch> _watches = new(StringComparer.Ordinal);

    private sealed record Watched(string Ticket_Id, string Workspace_Path);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var c = await db.OpenReadAsync(cancellationToken).ConfigureAwait(false);
        var rows = await c.QueryAsync<Watched>(new CommandDefinition(
            "SELECT ticket_id, workspace_path FROM ticket_workflow WHERE col IN ('testing', 'codeReview', 'done') AND workspace_path IS NOT NULL",
            cancellationToken: cancellationToken)).ConfigureAwait(false);
        foreach (var row in rows)
        {
            Start(row.Ticket_Id, row.Workspace_Path);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var id in _watches.Keys)
        {
            Stop(id);
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        foreach (var id in _watches.Keys)
        {
            Stop(id);
        }
    }

    public bool CanHandle(string eventType) => eventType == WorkflowEvents.Changed;

    public async Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        if (envelope.TicketId is not { } ticketId)
        {
            return;
        }

        var row = await engine.ReadRowAsync(ticketId, ct).ConfigureAwait(false);
        if (row is { Workspace_Path: { } path, Col: "testing" or "codeReview" or "done" })
        {
            Start(ticketId, path);
            if (row.Col == "done")
            {
                await RefreshDeliveryAsync(ticketId).ConfigureAwait(false);
            }
        }
        else
        {
            Stop(ticketId);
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
            watcher.Renamed += (_, e) => OnChange(watch, e.FullPath);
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
