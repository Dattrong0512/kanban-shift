using System.Globalization;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow.Evidence;

/// <summary>
/// Counts and deletes the evidence files of all runs (D34). It deletes files only: results, history and gates never change.
/// Files go when the user confirms it, when the user's "keep the latest N runs" rule applies, or when the ticket is removed.
/// </summary>
internal sealed class EvidenceManager(
    AppPaths paths,
    IEvidenceStore store,
    IEnumerable<IEvidenceSource> sources,
    IProjectsFacade projects,
    ITickets tickets,
    IAppSettings settings,
    ILogger<EvidenceManager> log) : ITicketRemovalHook, IEventHandler, IHostedService, IDisposable
{
    public const long DefaultWarnBytes = 2L * 1024 * 1024 * 1024;
    public const long MinWarnBytes = 10L * 1024 * 1024;
    public const long MaxWarnBytes = 1024L * 1024 * 1024 * 1024;
    public const int MaxKeepRuns = 1000;
    internal const string WarnKey = "evidence_warn_bytes";
    internal const string KeepKey = "evidence_keep_runs";
    private const string Off = "off";

    /// <summary>A cancelled run can still hold its files for a moment after its ticket was removed.</summary>
    internal static TimeSpan RemovalRetryDelay { get; set; } = TimeSpan.FromSeconds(3);

    private const int RemovalAttempts = 5;

    private readonly IEvidenceSource[] _sources = [.. sources];
    private readonly EvidenceFiles _files = new(paths, store.Root);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private Task _cleanup = Task.CompletedTask;

    private sealed record Known(string Kind, IEvidenceSource Source, EvidenceRun Run);

    private sealed record Snapshot(List<EvidenceFolder> Folders, Dictionary<string, Known> Runs);

    // ================================================================ read

    public async Task<EvidenceOverviewDto> GetAsync(CancellationToken ct = default)
    {
        var current = await GetSettingsAsync(ct).ConfigureAwait(false);
        if (!_files.IsSafe)
        {
            return new EvidenceOverviewDto(0, 0, [], current)
            {
                Problem = "The evidence folder is a link, so KanbanShift does not read or delete files in it.",
            };
        }

        var snapshot = await ReadAsync(ct).ConfigureAwait(false);
        var (names, cards) = await ReadNamesAsync(ct).ConfigureAwait(false);
        var entries = snapshot.Folders
            .Where(f => f.Files > 0 || f.Links > 0)
            .Select(f => ToDto(f, snapshot.Runs.GetValueOrDefault(f.Key), names, cards))
            .OrderByDescending(e => e.StartedAt ?? 0)
            .ThenBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new EvidenceOverviewDto(entries.Sum(e => e.SizeBytes), entries.Sum(e => e.Files), entries, current);
    }

    private static EvidenceEntryDto ToDto(EvidenceFolder folder, Known? known, Dictionary<string, string> names, Dictionary<string, TicketCardDto> cards)
    {
        var entry = new EvidenceEntryDto(folder.Key, folder.Files, folder.SizeBytes)
        {
            Links = folder.Links,
        };
        if (known is null)
        {
            return entry;
        }

        var card = cards.GetValueOrDefault(known.Run.TicketId);
        return entry with
        {
            Kind = known.Kind,
            TicketId = known.Run.TicketId,
            IssueKey = card?.IssueKey,
            Title = card?.Title,
            ProjectId = known.Run.ProjectId,
            ProjectName = names.GetValueOrDefault(known.Run.ProjectId),
            RunNumber = known.Run.Number,
            Result = known.Run.Result,
            StartedAt = known.Run.StartedAt,
            Running = known.Run.Running,
        };
    }

    private async Task<(Dictionary<string, string> Projects, Dictionary<string, TicketCardDto> Tickets)> ReadNamesAsync(CancellationToken ct)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var cards = new Dictionary<string, TicketCardDto>(StringComparer.Ordinal);
        foreach (var project in await projects.ListAsync(ct).ConfigureAwait(false))
        {
            names[project.Id] = project.Name;
            foreach (var card in await tickets.ListAsync(project.Id, ct).ConfigureAwait(false))
            {
                cards[card.Id] = card;
            }
        }

        return (names, cards);
    }

    /// <summary>
    /// The folders first, then the runs: a run is stored before its folder exists, so a folder without a run in this snapshot
    /// really has none.
    /// </summary>
    private async Task<Snapshot> ReadAsync(CancellationToken ct)
    {
        var folders = await Task.Run(_files.Scan, ct).ConfigureAwait(false);
        var runs = new Dictionary<string, Known>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in _sources)
        {
            foreach (var run in await source.ListRunsAsync(ct).ConfigureAwait(false))
            {
                runs[KeyOf(run)] = new Known(source.Kind, source, run);
            }
        }

        return new Snapshot(folders, runs);
    }

    private static string KeyOf(EvidenceRun run) => $"{run.TicketId}/{run.RunId}";

    // ================================================================ delete

    public async Task<DeleteEvidenceResult> DeleteAsync(DeleteEvidenceRequest request, CancellationToken ct = default)
    {
        var keys = (request.Keys ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (keys.Count == 0)
        {
            throw new WorkflowException("nothing_selected", "Select at least one run.");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var snapshot = await ReadAsync(ct).ConfigureAwait(false);
            var folders = snapshot.Folders.ToDictionary(f => f.Key, StringComparer.OrdinalIgnoreCase);
            // Only keys that this listing produced are accepted, so a request can never name a path of its own.
            var selected = keys.Where(folders.ContainsKey).Select(k => folders[k]).ToList();
            if (selected.Any(f => snapshot.Runs.GetValueOrDefault(f.Key)?.Run.Running == true))
            {
                throw new WorkflowException("evidence_in_use", "A selected run is still in progress. Stop it or wait until it ends.");
            }

            CheckConfirmed(selected, keys.Count, request.Files, request.SizeBytes);
            return await DeleteFoldersAsync(selected, snapshot).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void CheckConfirmed(List<EvidenceFolder> selected, int expectedEntries, int files, long bytes)
    {
        if (selected.Count != expectedEntries || selected.Sum(f => f.Files) != files || selected.Sum(f => f.SizeBytes) != bytes)
        {
            throw new WorkflowException("evidence_changed", "The evidence files changed since you looked at them. Check the list and confirm again.");
        }
    }

    /// <summary>Not cancellable: files that are gone must also be marked as deleted.</summary>
    private async Task<DeleteEvidenceResult> DeleteFoldersAsync(IReadOnlyList<EvidenceFolder> folders, Snapshot snapshot)
    {
        var failures = new List<EvidenceFailureDto>();
        var files = 0;
        long bytes = 0;
        foreach (var folder in folders)
        {
            var result = await Task.Run(() => _files.Delete(folder.Key)).ConfigureAwait(false);
            files += result.DeletedFiles;
            bytes += result.DeletedBytes;
            if (result.FailedFiles > 0)
            {
                failures.Add(new EvidenceFailureDto(folder.Key, result.FailedFiles, result.Reason ?? "The files could not be deleted."));
            }

            if (snapshot.Runs.TryGetValue(folder.Key, out var known))
            {
                await MarkMissingAsync(known.Source, known.Run).ConfigureAwait(false);
            }
        }

        if (files > 0)
        {
            log.LogInformation("Deleted {Files} evidence file(s), {Bytes} bytes.", files, bytes);
        }

        return new DeleteEvidenceResult(files, bytes, failures);
    }

    /// <summary>Marks every recorded file that is no longer in the run's own folder, however it disappeared.</summary>
    private async Task MarkMissingAsync(IEvidenceSource source, EvidenceRun run)
    {
        var recorded = await source.ListFilesAsync(run.RunId).ConfigureAwait(false);
        var gone = recorded.Where(f => !_files.Exists(KeyOf(run), f.RelativePath)).Select(f => f.Id).ToList();
        if (gone.Count > 0)
        {
            await source.MarkDeletedAsync(gone).ConfigureAwait(false);
        }
    }

    // ================================================================ settings and retention

    public async Task<EvidenceSettingsDto> GetSettingsAsync(CancellationToken ct = default)
    {
        var warn = await settings.GetValueAsync(WarnKey, ct).ConfigureAwait(false);
        var keep = await settings.GetValueAsync(KeepKey, ct).ConfigureAwait(false);
        return new EvidenceSettingsDto(
            long.TryParse(warn, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) && bytes is >= MinWarnBytes and <= MaxWarnBytes
                ? bytes
                : DefaultWarnBytes,
            int.TryParse(keep, NumberStyles.None, CultureInfo.InvariantCulture, out var runs) && runs is >= 1 and <= MaxKeepRuns ? runs : null);
    }

    public async Task<EvidenceRetentionPreviewDto> PreviewRetentionAsync(int keepRuns, CancellationToken ct = default)
    {
        CheckKeepRuns(keepRuns);
        var expired = Expired(await ReadAsync(ct).ConfigureAwait(false), keepRuns, null);
        return new EvidenceRetentionPreviewDto(expired.Count, expired.Sum(f => f.Files), expired.Sum(f => f.SizeBytes));
    }

    /// <summary>A rule that deletes files now needs the same confirmation as deleting by hand.</summary>
    public async Task<EvidenceSettingsDto> SaveSettingsAsync(UpdateEvidenceSettingsRequest request, CancellationToken ct = default)
    {
        if (request.WarnBytes is < MinWarnBytes or > MaxWarnBytes)
        {
            throw new WorkflowException("invalid", "Set the warning limit between 10 MB and 1 TB.");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var expired = new List<EvidenceFolder>();
            Snapshot? snapshot = null;
            if (request.KeepRuns is { } keep)
            {
                CheckKeepRuns(keep);
                snapshot = await ReadAsync(ct).ConfigureAwait(false);
                expired = Expired(snapshot, keep, null);
                CheckConfirmed(expired, expired.Count, request.Files, request.SizeBytes);
            }

            await settings.SetValueAsync(WarnKey, request.WarnBytes.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
            await settings.SetValueAsync(KeepKey, request.KeepRuns?.ToString(CultureInfo.InvariantCulture) ?? Off, ct).ConfigureAwait(false);
            if (snapshot is not null)
            {
                await DeleteFoldersAsync(expired, snapshot).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }

        return await GetSettingsAsync(ct).ConfigureAwait(false);
    }

    private static void CheckKeepRuns(int keepRuns)
    {
        if (keepRuns is < 1 or > MaxKeepRuns)
        {
            throw new WorkflowException("invalid", $"Keep between 1 and {MaxKeepRuns} runs. The latest run is always kept.");
        }
    }

    /// <summary>Folders of runs older than the latest <paramref name="keepRuns"/> of their ticket. Test and QA runs are counted apart.</summary>
    private static List<EvidenceFolder> Expired(Snapshot snapshot, int keepRuns, string? ticketId)
    {
        var expired = snapshot.Runs.Values
            .Where(k => ticketId is null || k.Run.TicketId == ticketId)
            .GroupBy(k => (k.Kind, k.Run.TicketId))
            .SelectMany(g => g.OrderByDescending(k => k.Run.Number).Skip(Math.Max(1, keepRuns)))
            .Where(k => !k.Run.Running)
            .Select(k => KeyOf(k.Run))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. snapshot.Folders.Where(f => f.Files > 0 && expired.Contains(f.Key))];
    }

    internal async Task ApplyRetentionAsync(string? ticketId, CancellationToken ct = default)
    {
        if ((await GetSettingsAsync(ct).ConfigureAwait(false)).KeepRuns is not { } keep)
        {
            return;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var snapshot = await ReadAsync(ct).ConfigureAwait(false);
            await DeleteFoldersAsync(Expired(snapshot, keep, ticketId), snapshot).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public bool CanHandle(string eventType) => eventType is WorkflowEvents.Changed or EvidenceEvents.RunFinished;

    public Task HandleAsync(EventEnvelope envelope, CancellationToken ct) =>
        envelope.TicketId is { } ticketId ? ApplyRetentionAsync(ticketId, ct) : Task.CompletedTask;

    // ================================================================ removed tickets

    public async Task OnTicketRemovedAsync(string ticketId, CancellationToken ct = default)
    {
        if (!await RemoveTicketFilesAsync(ticketId, ct).ConfigureAwait(false))
        {
            var previous = _cleanup;
            _cleanup = Task.Run(() => RetryRemovalAsync(previous, ticketId, _stop.Token), CancellationToken.None);
        }
    }

    private async Task RetryRemovalAsync(Task previous, string ticketId, CancellationToken ct)
    {
        try
        {
            await previous.ConfigureAwait(false);
            for (var attempt = 0; attempt < RemovalAttempts; attempt++)
            {
                await Task.Delay(RemovalRetryDelay, ct).ConfigureAwait(false);
                if (await RemoveTicketFilesAsync(ticketId, ct).ConfigureAwait(false))
                {
                    return;
                }
            }

            log.LogWarning("Some evidence files of a removed ticket are in use. KanbanShift tries again at the next start.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Closing: the next start removes what is left.
        }
        catch (Exception ex)
        {
            log.LogWarning("Evidence of a removed ticket could not be deleted ({Error}).", ex.GetType().Name);
        }
    }

    /// <returns>True when nothing of the ticket is left.</returns>
    private async Task<bool> RemoveTicketFilesAsync(string ticketId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var snapshot = await ReadAsync(ct).ConfigureAwait(false);
            var prefix = ticketId + "/";
            var folders = snapshot.Folders.Where(f => f.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
            var idle = folders.Where(f => snapshot.Runs.GetValueOrDefault(f.Key)?.Run.Running != true).ToList();
            var result = await DeleteFoldersAsync(idle, snapshot).ConfigureAwait(false);
            _files.RemoveIfEmpty(ticketId);
            return result.Failures.Count == 0 && idle.Count == folders.Count;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cleanup = Task.Run(() => CleanUpAtStartAsync(_stop.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>Finishes what the last session could not: files of removed tickets that were in use, and the retention rule.</summary>
    private async Task CleanUpAtStartAsync(CancellationToken ct)
    {
        try
        {
            var snapshot = await ReadAsync(ct).ConfigureAwait(false);
            var projectIds = (await projects.ListAsync(ct).ConfigureAwait(false)).Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            var candidates = snapshot.Folders
                .Select(f => snapshot.Runs.GetValueOrDefault(f.Key)?.Run)
                .Where(r => r is not null && projectIds.Contains(r.ProjectId))
                .Select(r => r!.TicketId)
                .Distinct(StringComparer.Ordinal);
            foreach (var ticketId in candidates)
            {
                if (await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) is null)
                {
                    await RemoveTicketFilesAsync(ticketId, ct).ConfigureAwait(false);
                }
            }

            await ApplyRetentionAsync(null, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Closing.
        }
        catch (Exception ex)
        {
            log.LogWarning("The evidence cleanup at start failed ({Error}).", ex.GetType().Name);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await _cleanup.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // Shutting down; the next start finishes the cleanup.
        }
    }

    public void Dispose()
    {
        _stop.Dispose();
        _gate.Dispose();
    }
}
