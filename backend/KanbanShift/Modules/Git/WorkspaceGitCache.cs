using System.Collections.Concurrent;

namespace KanbanShift.Modules.Git;

/// <summary>
/// Per-workspace in-memory metadata cache and in-flight read coalescer.
/// Invalidated immediately on <see cref="RepoWatcher.ChangedEvent"/> or any Git write operation
/// (stage, unstage, commit, push, switch, merge, fetch, worktree create/remove).
/// </summary>
internal sealed class WorkspaceGitCache
{
    internal sealed record HeadSnapshot(
        string? Branch,
        bool Detached,
        string? HeadSha,
        bool HasCommits,
        string? HeadFileContent);

    internal sealed record MergeBaseSnapshot(string BaseCommit, string MergeBaseSha);

    internal readonly record struct FileStatusFlags(bool Staged, bool Unstaged, bool Conflicted);

    private sealed record RemoteSnapshot(IReadOnlyList<string> Names, DateTime ConfigWriteUtc, long ConfigLength);

    private sealed record FetchHeadSnapshot(long? LastFetchedAt, DateTime WriteUtc, bool Existed);

    private sealed class WorkspaceEntry
    {
        public readonly Lock Gate = new();

        public long Generation;

        public string? GitDir;

        public string? GitCommonDir;

        public HeadSnapshot? Head;

        public string? DefaultBase;

        public Dictionary<string, MergeBaseSnapshot> MergeBases { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, IReadOnlyDictionary<string, string>> RenameMaps { get; } = new(StringComparer.Ordinal);

        public IReadOnlySet<string>? UntrackedFiles;

        public IReadOnlyDictionary<string, FileStatusFlags>? StatusFlags;

        public RemoteSnapshot? Remote;

        public FetchHeadSnapshot? FetchHead;

        public Dictionary<string, object> InFlight { get; } = new(StringComparer.Ordinal);

        public void ResetUnlocked()
        {
            Generation++;
            Head = null;
            DefaultBase = null;
            MergeBases.Clear();
            RenameMaps.Clear();
            UntrackedFiles = null;
            StatusFlags = null;
            Remote = null;
            FetchHead = null;
            InFlight.Clear();
        }

        public void RemoveInFlight(string key, object operation)
        {
            lock (Gate)
            {
                if (InFlight.TryGetValue(key, out var current) && ReferenceEquals(current, operation))
                {
                    InFlight.Remove(key);
                }
            }
        }
    }

    private sealed class InFlightOperation<T> : IDisposable
    {
        private readonly WorkspaceEntry _entry;
        private readonly string _key;
        private readonly Func<CancellationToken, Task<T>> _factory;
        private readonly CancellationTokenSource _cts = new();
        private readonly Lock _lock = new();
        private readonly TaskCompletionSource<Task<T>> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task<T> _task;
        private int _waiters = 1;
        private int _disposed;
        private bool _closed;
        private bool _completed;

        public InFlightOperation(WorkspaceEntry entry, string key, Func<CancellationToken, Task<T>> factory)
        {
            _entry = entry;
            _key = key;
            _factory = factory;
            _task = _started.Task.Unwrap();
        }

        public void Start()
        {
            _started.SetResult(RunAsync());
            _ = _task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        public bool TryAddWaiter()
        {
            lock (_lock)
            {
                if (_closed || _completed)
                {
                    return false;
                }

                _waiters++;
                return true;
            }
        }

        public async Task<T> WaitAsync(CancellationToken ct)
        {
            var released = 0;
            using var registration = ct.Register(() =>
            {
                if (Interlocked.Exchange(ref released, 1) == 0)
                {
                    ReleaseWaiter();
                }
            });

            try
            {
                return await _task.WaitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                if (Interlocked.Exchange(ref released, 1) == 0)
                {
                    ReleaseWaiter();
                }
            }
        }

        private async Task<T> RunAsync()
        {
            try
            {
                _cts.Token.ThrowIfCancellationRequested();
                return await _factory(_cts.Token).ConfigureAwait(false);
            }
            finally
            {
                lock (_lock)
                {
                    _completed = true;
                    _closed = true;
                }

                _entry.RemoveInFlight(_key, this);
                Dispose();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _cts.Dispose();
            }
        }

        private void ReleaseWaiter()
        {
            var shouldCancel = false;

            lock (_lock)
            {
                if (_waiters <= 0)
                {
                    return;
                }

                _waiters--;

                if (_waiters == 0 && !_completed)
                {
                    _closed = true;
                    shouldCancel = true;
                }
            }

            if (shouldCancel)
            {
                _entry.RemoveInFlight(_key, this);

                try
                {
                    _cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Operation already completed and disposed the CTS.
                }
            }
        }
    }

    private readonly ConcurrentDictionary<string, WorkspaceEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    internal static string NormalizeKey(string workspacePath) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspacePath));

    public long GetGeneration(string workspacePath)
    {
        var entry = GetOrCreate(workspacePath);

        lock (entry.Gate)
        {
            return entry.Generation;
        }
    }

    public void Invalidate(string workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath))
        {
            return;
        }

        string key;

        try
        {
            key = NormalizeKey(workspacePath);
        }
        catch (ArgumentException)
        {
            return;
        }

        if (!_entries.TryGetValue(key, out var entry))
        {
            return;
        }

        lock (entry.Gate)
        {
            entry.ResetUnlocked();
        }
    }

    /// <summary>Invalidates this workspace and any sibling worktrees sharing the same common Git directory.</summary>
    public void InvalidateRepository(string workspacePath)
    {
        Invalidate(workspacePath);

        if (!TryResolveGitDirs(workspacePath, out _, out var commonDir))
        {
            return;
        }

        var normalizedCommon = NormalizeKey(commonDir);

        foreach (var entry in _entries.Values)
        {
            lock (entry.Gate)
            {
                if (entry.GitCommonDir is not null
                    && string.Equals(entry.GitCommonDir, normalizedCommon, StringComparison.OrdinalIgnoreCase))
                {
                    entry.ResetUnlocked();
                }
            }
        }
    }

    public Task<T> CoalesceAsync<T>(
        string workspacePath,
        string operationKey,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var entry = GetOrCreate(workspacePath);
        InFlightOperation<T>? operation = null;
        var created = false;

        lock (entry.Gate)
        {
            if (entry.InFlight.TryGetValue(operationKey, out var existing)
                && existing is InFlightOperation<T> typed
                && typed.TryAddWaiter())
            {
                operation = typed;
            }
            else
            {
                operation = new InFlightOperation<T>(entry, operationKey, factory);
                entry.InFlight[operationKey] = operation;
                created = true;
            }
        }

        var result = operation.WaitAsync(ct);
        if (created)
        {
            operation.Start();
        }

        return result;
    }

    public bool TryGetHead(string workspacePath, out HeadSnapshot head)
    {
        var entry = GetOrCreate(workspacePath);
        var currentHeadFile = TryReadHeadFileContent(workspacePath);

        lock (entry.Gate)
        {
            if (entry.Head is null)
            {
                head = null!;
                return false;
            }

            if (currentHeadFile is not null
                && entry.Head.HeadFileContent is not null
                && !string.Equals(currentHeadFile, entry.Head.HeadFileContent, StringComparison.Ordinal))
            {
                entry.ResetUnlocked();
                head = null!;
                return false;
            }

            head = entry.Head;
            return true;
        }
    }

    public void SetHead(string workspacePath, long expectedGeneration, string? branch, bool detached, string? headSha, bool hasCommits)
    {
        var entry = GetOrCreate(workspacePath);
        var headFile = TryReadHeadFileContent(workspacePath);
        EnsureGitDirsUnlocked(workspacePath, entry);

        lock (entry.Gate)
        {
            if (entry.Generation != expectedGeneration)
            {
                return;
            }

            if (entry.Head is not null && !string.Equals(entry.Head.HeadSha, headSha, StringComparison.Ordinal))
            {
                entry.MergeBases.Clear();
                entry.RenameMaps.Clear();
            }

            entry.Head = new HeadSnapshot(branch, detached, headSha, hasCommits, headFile);
        }
    }

    /// <summary>
    /// Reads the current branch directly from <c>.git/HEAD</c> without spawning a git process.
    /// Falls back to <c>false</c> only when the Git directory cannot be inspected on disk.
    /// </summary>
    public bool TryReadCurrentBranchFast(string workspacePath, out string? branch)
    {
        if (!TryReadHeadFromDisk(workspacePath, out var diskBranch, out _, out var rawContent))
        {
            branch = null;
            return false;
        }

        var entry = GetOrCreate(workspacePath);

        lock (entry.Gate)
        {
            if (entry.Head is not null
                && entry.Head.HeadFileContent is not null
                && !string.Equals(entry.Head.HeadFileContent, rawContent, StringComparison.Ordinal))
            {
                entry.ResetUnlocked();
            }
        }

        branch = diskBranch;
        return true;
    }

    public bool TryGetDefaultBase(string workspacePath, out string defaultBase)
    {
        var entry = GetOrCreate(workspacePath);

        lock (entry.Gate)
        {
            if (entry.DefaultBase is not null)
            {
                defaultBase = entry.DefaultBase;
                return true;
            }

            defaultBase = "";
            return false;
        }
    }

    public void SetDefaultBase(string workspacePath, long expectedGeneration, string defaultBase)
    {
        var entry = GetOrCreate(workspacePath);

        lock (entry.Gate)
        {
            if (entry.Generation != expectedGeneration)
            {
                return;
            }

            entry.DefaultBase = defaultBase;
        }
    }

    public bool TryGetMergeBase(string workspacePath, string baseRef, out MergeBaseSnapshot mergeBase)
    {
        var entry = GetOrCreate(workspacePath);

        lock (entry.Gate)
        {
            return entry.MergeBases.TryGetValue(baseRef, out mergeBase!);
        }
    }

    public void SetMergeBase(string workspacePath, long expectedGeneration, string baseRef, string baseCommit, string mergeBaseSha)
    {
        var entry = GetOrCreate(workspacePath);

        lock (entry.Gate)
        {
            if (entry.Generation != expectedGeneration)
            {
                return;
            }

            entry.MergeBases[baseRef] = new MergeBaseSnapshot(baseCommit, mergeBaseSha);
        }
    }

    public bool TryGetRenameMap(string workspacePath, string baseRevision, out IReadOnlyDictionary<string, string> renameMap)
    {
        var entry = GetOrCreate(workspacePath);

        lock (entry.Gate)
        {
            return entry.RenameMaps.TryGetValue(baseRevision, out renameMap!);
        }
    }

    public void SetRenameMap(string workspacePath, long expectedGeneration, string baseRevision, IReadOnlyDictionary<string, string> renameMap)
    {
        var entry = GetOrCreate(workspacePath);

        lock (entry.Gate)
        {
            if (entry.Generation != expectedGeneration)
            {
                return;
            }

            entry.RenameMaps[baseRevision] = renameMap;
        }
    }

    public bool TryGetUntrackedFiles(string workspacePath, out IReadOnlySet<string> untrackedFiles)
    {
        var entry = GetOrCreate(workspacePath);

        lock (entry.Gate)
        {
            if (entry.UntrackedFiles is not null)
            {
                untrackedFiles = entry.UntrackedFiles;
                return true;
            }

            untrackedFiles = null!;
            return false;
        }
    }

    public void SetUntrackedFiles(string workspacePath, long expectedGeneration, IReadOnlySet<string> untrackedFiles)
    {
        var entry = GetOrCreate(workspacePath);

        lock (entry.Gate)
        {
            if (entry.Generation != expectedGeneration)
            {
                return;
            }

            entry.UntrackedFiles = untrackedFiles;
        }
    }

    public bool TryGetStatusFlags(string workspacePath, out IReadOnlyDictionary<string, FileStatusFlags> statusFlags)
    {
        var entry = GetOrCreate(workspacePath);

        lock (entry.Gate)
        {
            if (entry.StatusFlags is not null)
            {
                statusFlags = entry.StatusFlags;
                return true;
            }

            statusFlags = null!;
            return false;
        }
    }

    public void SetStatusFlags(string workspacePath, long expectedGeneration, IReadOnlyDictionary<string, FileStatusFlags> statusFlags)
    {
        var entry = GetOrCreate(workspacePath);

        lock (entry.Gate)
        {
            if (entry.Generation != expectedGeneration)
            {
                return;
            }

            entry.StatusFlags = statusFlags;
        }
    }

    public bool TryGetRemotes(string workspacePath, out IReadOnlyList<string> remotes)
    {
        var entry = GetOrCreate(workspacePath);
        var commonDir = GetCommonDirFast(workspacePath, entry);

        if (commonDir is null)
        {
            remotes = [];
            return false;
        }

        var config = new FileInfo(Path.Combine(commonDir, "config"));

        lock (entry.Gate)
        {
            if (entry.Remote is not null
                && config.Exists
                && entry.Remote.ConfigWriteUtc == config.LastWriteTimeUtc
                && entry.Remote.ConfigLength == config.Length)
            {
                remotes = entry.Remote.Names;
                return true;
            }

            remotes = [];
            return false;
        }
    }

    public void SetRemotes(string workspacePath, long expectedGeneration, IReadOnlyList<string> remotes)
    {
        var entry = GetOrCreate(workspacePath);
        var commonDir = GetCommonDirFast(workspacePath, entry);

        if (commonDir is null)
        {
            return;
        }

        var config = new FileInfo(Path.Combine(commonDir, "config"));

        if (!config.Exists)
        {
            return;
        }

        lock (entry.Gate)
        {
            if (entry.Generation != expectedGeneration)
            {
                return;
            }

            entry.Remote = new RemoteSnapshot(remotes, config.LastWriteTimeUtc, config.Length);
        }
    }

    public bool TryGetLastFetchedAt(string workspacePath, out long? lastFetchedAt)
    {
        var entry = GetOrCreate(workspacePath);
        var commonDir = GetCommonDirFast(workspacePath, entry);

        if (commonDir is null)
        {
            lastFetchedAt = null;
            return false;
        }

        var fetchHead = new FileInfo(Path.Combine(commonDir, "FETCH_HEAD"));
        var exists = fetchHead.Exists;
        var writeUtc = exists ? fetchHead.LastWriteTimeUtc : DateTime.MinValue;

        lock (entry.Gate)
        {
            if (entry.FetchHead is not null
                && entry.FetchHead.Existed == exists
                && (!exists || entry.FetchHead.WriteUtc == writeUtc))
            {
                lastFetchedAt = entry.FetchHead.LastFetchedAt;
                return true;
            }

            var timestamp = exists ? new DateTimeOffset(writeUtc).ToUnixTimeMilliseconds() : (long?)null;
            entry.FetchHead = new FetchHeadSnapshot(timestamp, writeUtc, exists);
            lastFetchedAt = timestamp;
            return true;
        }
    }

    public void SetGitCommonDir(string workspacePath, string commonDir)
    {
        if (string.IsNullOrWhiteSpace(commonDir))
        {
            return;
        }

        var entry = GetOrCreate(workspacePath);
        var normalized = NormalizeKey(commonDir);

        lock (entry.Gate)
        {
            entry.GitCommonDir = normalized;
        }
    }

    private WorkspaceEntry GetOrCreate(string workspacePath) =>
        _entries.GetOrAdd(NormalizeKey(workspacePath), static _ => new WorkspaceEntry());

    private static void EnsureGitDirsUnlocked(string workspacePath, WorkspaceEntry entry)
    {
        if (entry.GitCommonDir is not null && entry.GitDir is not null)
        {
            return;
        }

        if (!TryResolveGitDirs(workspacePath, out var gitDir, out var commonDir))
        {
            return;
        }

        lock (entry.Gate)
        {
            entry.GitDir ??= NormalizeKey(gitDir);
            entry.GitCommonDir ??= NormalizeKey(commonDir);
        }
    }

    private static string? GetCommonDirFast(string workspacePath, WorkspaceEntry entry)
    {
        lock (entry.Gate)
        {
            if (entry.GitCommonDir is not null)
            {
                return entry.GitCommonDir;
            }
        }

        if (!TryResolveGitDirs(workspacePath, out var gitDir, out var commonDir))
        {
            return null;
        }

        var normalizedGit = NormalizeKey(gitDir);
        var normalizedCommon = NormalizeKey(commonDir);

        lock (entry.Gate)
        {
            entry.GitDir ??= normalizedGit;
            entry.GitCommonDir ??= normalizedCommon;
            return entry.GitCommonDir;
        }
    }

    private static string? TryReadHeadFileContent(string workspacePath) =>
        TryReadHeadFromDisk(workspacePath, out _, out _, out var content) ? content : null;

    internal static bool TryReadHeadFromDisk(string workspacePath, out string? branch, out bool detached, out string rawContent)
    {
        branch = null;
        detached = false;
        rawContent = "";

        if (!TryResolveGitDirs(workspacePath, out var gitDir, out _))
        {
            return false;
        }

        var headPath = Path.Combine(gitDir, "HEAD");

        try
        {
            if (!File.Exists(headPath))
            {
                return false;
            }

            rawContent = File.ReadAllText(headPath).Trim();

            if (rawContent.Length == 0)
            {
                return false;
            }

            const string headsPrefix = "ref: refs/heads/";

            if (rawContent.StartsWith(headsPrefix, StringComparison.Ordinal))
            {
                branch = rawContent[headsPrefix.Length..].Trim();
                detached = false;
                return true;
            }

            detached = true;
            branch = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    internal static bool TryResolveGitDirs(string workspacePath, out string gitDir, out string commonDir)
    {
        gitDir = "";
        commonDir = "";

        try
        {
            var dotGit = Path.Combine(workspacePath, ".git");

            if (Directory.Exists(dotGit))
            {
                var full = Path.GetFullPath(dotGit);
                gitDir = full;
                commonDir = full;
                return true;
            }

            if (!File.Exists(dotGit))
            {
                return false;
            }

            var line = File.ReadLines(dotGit).FirstOrDefault(l => l.StartsWith("gitdir:", StringComparison.Ordinal));

            if (line is null)
            {
                return false;
            }

            var resolvedGitDir = Path.GetFullPath(Path.Combine(workspacePath, line["gitdir:".Length..].Trim()));

            if (!Directory.Exists(resolvedGitDir))
            {
                return false;
            }

            var commonFile = Path.Combine(resolvedGitDir, "commondir");
            var resolvedCommon = File.Exists(commonFile)
                ? Path.GetFullPath(Path.Combine(resolvedGitDir, File.ReadAllText(commonFile).Trim()))
                : resolvedGitDir;

            if (!Directory.Exists(resolvedCommon))
            {
                return false;
            }

            gitDir = resolvedGitDir;
            commonDir = resolvedCommon;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}
