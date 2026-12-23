using System.Text;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Modules.Git;

/// <summary>
/// Diff in two modes:
/// - Current: HEAD ↔ working tree (staged + unstaged), untracked files listed separately;
/// - Base: merge-base(base, HEAD) ↔ working tree — "everything this branch changes".
/// Never fetches. Files over 1 MB or 5 000 lines only report stats unless <c>force=true</c>.
/// </summary>
internal sealed class GitDiffService(WorkspaceGitCache? cache = null)
{
    public const long MaxFileBytes = 1024 * 1024;
    public const long ForcedMaxFileBytes = 20L * 1024 * 1024;
    public const long MaxInlineFileBytes = 512 * 1024;
    public const long ForcedMaxInlineFileBytes = 2L * 1024 * 1024;
    public const long MaxBatchContentBytes = 8L * 1024 * 1024;
    internal const long MaxUntrackedStatsBudgetBytes = MaxBatchContentBytes;
    public const int MaxPatchLines = 5000;
    internal const int MaxUntrackedFilesForLineCount = 50;
    internal const long MaxUntrackedFileBytesForLineCount = 256 * 1024;
    internal const long MaxTotalUntrackedBytesForLineCount = 2L * 1024 * 1024;
    private static readonly TimeSpan LightweightStatsTimeout = TimeSpan.FromSeconds(5);

    internal sealed record LightweightDiffStats(int FilesChanged, int LinesAdded, int LinesRemoved);

    /// <summary>The empty tree object; diffing against it shows everything as added (repository without commits).</summary>
    internal const string EmptyTree = "4b825dc642cb6eb9a060e54bf8d69288fbee4904";

    private readonly WorkspaceGitCache _cache = cache ?? new WorkspaceGitCache();

    public Task<DiffSummary> GetSummaryAsync(string repo, DiffMode mode, string? baseRef, CancellationToken ct = default)
    {
        var trimmedBase = baseRef?.Trim() ?? "";
        var key = $"diff:summary:{mode}:{trimmedBase}";
        return _cache.CoalesceAsync(repo, key, innerCt => ComputeSummaryAsync(repo, mode, baseRef, innerCt), ct);
    }

    public Task<FileDiff> GetFileDiffAsync(string repo, DiffMode mode, string? baseRef, string path, CancellationToken ct = default) =>
        GetFileDiffAsync(repo, mode, baseRef, path, force: false, ct);

    public Task<FileDiff> GetFileDiffAsync(string repo, DiffMode mode, string? baseRef, string path, bool force, CancellationToken ct = default)
    {
        var relative = GitRefs.NormalizeRelativePath(repo, path);
        var trimmedBase = baseRef?.Trim() ?? "";
        var key = $"diff:file:{mode}:{trimmedBase}:{relative}:{(force ? "1" : "0")}";
        return _cache.CoalesceAsync(repo, key, innerCt => ComputeFileDiffAsync(repo, mode, baseRef, relative, force, innerCt), ct);
    }

    public Task<WorkspaceChangesDto> GetChangesAsync(
        string repo,
        DiffMode mode,
        string? baseRef,
        bool includeContent = true,
        IReadOnlyList<string>? paths = null,
        bool force = false,
        CancellationToken ct = default)
    {
        var normalizedPaths = NormalizeRequestedPaths(repo, paths);
        var trimmedBase = baseRef?.Trim() ?? "";
        var pathsKey = normalizedPaths is null ? "*" : string.Join('\0', normalizedPaths);
        var key = $"diff:changes:{mode}:{trimmedBase}:{(includeContent ? "1" : "0")}:{(force ? "1" : "0")}:{pathsKey}";
        return _cache.CoalesceAsync(
            repo,
            key,
            innerCt => ComputeChangesAsync(repo, mode, baseRef, includeContent, normalizedPaths, force, innerCt),
            ct);
    }

    internal static readonly string[] DefaultBaseNames = ["main", "master", "origin/main", "origin/master"];

    /// <summary>Default base branch: optional project override, else remote HEAD (e.g. origin/main), else main, else master.</summary>
    public static Task<string> DetectDefaultBaseAsync(string repo, CancellationToken ct) =>
        DetectDefaultBaseAsync(repo, null, ct);

    /// <summary>Default base branch: <paramref name="preferredBase"/> if set and valid in Git, else origin/HEAD, else main, else master.</summary>
    public static async Task<string> DetectDefaultBaseAsync(string repo, string? preferredBase, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(preferredBase))
        {
            var candidate = preferredBase.Trim();
            if (!candidate.StartsWith('-') && candidate.Length <= 250)
            {
                var exists = await GitRunner
                    .RunAsync(repo, ["rev-parse", "--verify", "--quiet", "--end-of-options", candidate + "^{commit}"], readOnly: true, ct: ct)
                    .ConfigureAwait(false);
                if (exists.Ok)
                {
                    return candidate;
                }
            }
        }

        var originHead = await GitRunner
            .RunAsync(repo, ["symbolic-ref", "--quiet", "--short", "refs/remotes/origin/HEAD"], readOnly: true, ct: ct)
            .ConfigureAwait(false);

        if (originHead.Ok && originHead.Stdout.Trim().Length > 0)
        {
            return originHead.Stdout.Trim();
        }

        foreach (var candidate in DefaultBaseNames)
        {
            var exists = await GitRunner
                .RunAsync(repo, ["rev-parse", "--verify", "--quiet", candidate + "^{commit}"], readOnly: true, ct: ct)
                .ConfigureAwait(false);

            if (exists.Ok)
            {
                return candidate;
            }
        }

        return "main";
    }

    private async Task<DiffSummary> ComputeSummaryAsync(string repo, DiffMode mode, string? baseRef, CancellationToken ct)
    {
        var generation = _cache.GetGeneration(repo);
        var (baseRevision, label, mergeBase) = await ResolveBaseAsync(repo, mode, baseRef, generation, ct).ConfigureAwait(false);

        var tracked = await DiffTrackedAsync(repo, baseRevision, generation, withCounts: true, ct).ConfigureAwait(false);
        var untrackedSet = await GetUntrackedFilesAsync(repo, generation, ct).ConfigureAwait(false);
        var untracked = untrackedSet.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        var files = tracked.Files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();

        return new DiffSummary(mode, label, mergeBase, files, untracked);
    }

    private sealed class ChangeCandidate
    {
        public required string Path { get; init; }

        public string? OldPath { get; init; }

        public required string Status { get; set; }

        public FileDiffKind Kind { get; set; } = FileDiffKind.File;

        public required bool Untracked { get; init; }

        public required bool Staged { get; init; }

        public required bool Unstaged { get; init; }

        public bool Binary { get; set; }

        public bool TooLarge { get; set; }

        public bool ContentOmitted { get; set; }

        public int Additions { get; set; }

        public int Deletions { get; set; }

        public byte[]? OldBytes { get; set; }

        public byte[]? NewBytes { get; set; }

        public string? OldBlobSpec { get; set; }
    }

    private async Task<WorkspaceChangesDto> ComputeChangesAsync(
        string repo,
        DiffMode mode,
        string? baseRef,
        bool includeContent,
        IReadOnlyList<string>? normalizedPaths,
        bool force,
        CancellationToken ct)
    {
        var generation = _cache.GetGeneration(repo);
        var head = await GetHeadAsync(repo, generation, ct).ConfigureAwait(false);
        var (baseRevision, baseLabel, mergeBaseSha) = await ResolveBaseAsync(repo, mode, baseRef, generation, ct).ConfigureAwait(false);

        var trackedTask = DiffTrackedAsync(repo, baseRevision, generation, withCounts: true, ct);
        var statusTask = GetStatusFlagsAndUntrackedAsync(repo, generation, ct);

        await Task.WhenAll(trackedTask, statusTask).ConfigureAwait(false);

        var tracked = await trackedTask.ConfigureAwait(false);
        var (statusFlags, untrackedSet) = await statusTask.ConfigureAwait(false);

        var candidates = new Dictionary<string, ChangeCandidate>(StringComparer.Ordinal);

        foreach (var file in tracked.Files)
        {
            var flags = LookupStatusFlags(statusFlags, file.Path);
            var status = flags.Conflicted ? "conflicted" : MapDiffStatusName(file.Status);
            var staged = !flags.Conflicted && flags.Staged;
            var unstaged = !flags.Conflicted && flags.Unstaged;

            candidates[file.Path] = new ChangeCandidate
            {
                Path = file.Path,
                OldPath = file.OldPath,
                Status = status,
                Untracked = false,
                Staged = staged,
                Unstaged = unstaged,
                Binary = file.Binary,
                Additions = file.Additions,
                Deletions = file.Deletions,
            };
        }

        foreach (var (rawPath, flags) in statusFlags)
        {
            if (!flags.Conflicted)
            {
                continue;
            }

            var key = rawPath.TrimEnd('/');
            if (key.Length == 0 || candidates.ContainsKey(key))
            {
                continue;
            }

            candidates[key] = new ChangeCandidate
            {
                Path = key,
                OldPath = null,
                Status = "conflicted",
                Untracked = false,
                Staged = false,
                Unstaged = false,
            };
        }

        foreach (var rawUntracked in untrackedSet)
        {
            var trimmed = rawUntracked.TrimEnd('/');
            if (trimmed.Length == 0 || candidates.ContainsKey(trimmed) || candidates.ContainsKey(rawUntracked))
            {
                continue;
            }

            candidates[trimmed] = new ChangeCandidate
            {
                Path = trimmed,
                OldPath = null,
                Status = "untracked",
                Untracked = true,
                Staged = false,
                Unstaged = false,
            };
        }

        List<ChangeCandidate> targetCandidates;

        if (normalizedPaths is { Count: > 0 })
        {
            var filter = new HashSet<string>(normalizedPaths, StringComparer.OrdinalIgnoreCase);
            targetCandidates = candidates.Values
                .Where(c => filter.Contains(c.Path) || (c.OldPath is not null && filter.Contains(c.OldPath)))
                .OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.Path, StringComparer.Ordinal)
                .ToList();
        }
        else
        {
            targetCandidates = candidates.Values
                .OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.Path, StringComparer.Ordinal)
                .ToList();
        }

        var allowForcedLimit = force && (normalizedPaths is { Count: 1 } || targetCandidates.Count == 1);
        var maxFileBytes = allowForcedLimit ? ForcedMaxInlineFileBytes : MaxInlineFileBytes;
        const long batchBudgetBytes = MaxBatchContentBytes;
        long tentativeNewBytes = 0;
        long untrackedStatsBytesRead = 0;

        foreach (var candidate in targetCandidates)
        {
            if (candidate.Status == "deleted")
            {
                if (!includeContent && !candidate.Binary)
                {
                    candidate.ContentOmitted = true;
                }

                continue;
            }

            var fullPath = Path.Combine(repo, candidate.Path.Replace('/', Path.DirectorySeparatorChar));

            if (!PathContainment.TryResolveInsideRoot(repo, fullPath, out var safePath, allowRoot: false))
            {
                if (IsSymlinkLeafInsideRoot(repo, fullPath))
                {
                    candidate.Kind = FileDiffKind.Symlink;
                }
                else if (includeContent)
                {
                    candidate.ContentOmitted = true;
                }

                continue;
            }

            if (Directory.Exists(safePath))
            {
                candidate.Kind = GitRefs.HasGitMarker(safePath) ? FileDiffKind.NestedRepository : FileDiffKind.Directory;
                continue;
            }

            var info = new FileInfo(safePath);

            if (!info.Exists)
            {
                continue;
            }

            if (candidate.Binary)
            {
                continue;
            }

            if (!includeContent)
            {
                if (candidate.Untracked)
                {
                    untrackedStatsBytesRead = await PopulateUntrackedStatsAsync(
                        candidate,
                        safePath,
                        info.Length,
                        untrackedStatsBytesRead,
                        ct).ConfigureAwait(false);
                    if (candidate.Binary)
                    {
                        continue;
                    }
                }

                if (info.Length > maxFileBytes)
                {
                    candidate.TooLarge = true;
                }

                candidate.ContentOmitted = true;
                continue;
            }

            if (info.Length > maxFileBytes)
            {
                if (candidate.Untracked)
                {
                    untrackedStatsBytesRead = await PopulateUntrackedStatsAsync(
                        candidate,
                        safePath,
                        info.Length,
                        untrackedStatsBytesRead,
                        ct).ConfigureAwait(false);
                    if (candidate.Binary)
                    {
                        continue;
                    }
                }

                candidate.TooLarge = true;
                candidate.ContentOmitted = true;
                continue;
            }

            if (tentativeNewBytes + info.Length > batchBudgetBytes)
            {
                if (candidate.Untracked)
                {
                    untrackedStatsBytesRead = await PopulateUntrackedStatsAsync(
                        candidate,
                        safePath,
                        info.Length,
                        untrackedStatsBytesRead,
                        ct).ConfigureAwait(false);
                    if (candidate.Binary)
                    {
                        continue;
                    }
                }

                candidate.ContentOmitted = true;
                continue;
            }

            byte[] bytes;
            try
            {
                bytes = await File.ReadAllBytesAsync(safePath, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                candidate.ContentOmitted = true;
                continue;
            }

            if (IsBinaryBytes(bytes))
            {
                candidate.Binary = true;
                candidate.Additions = 0;
                candidate.Deletions = 0;
                continue;
            }

            if (candidate.Untracked)
            {
                candidate.Additions = CountLogicalLines(bytes);
            }

            candidate.NewBytes = bytes;
            tentativeNewBytes += bytes.Length;
        }

        if (includeContent && !string.Equals(baseRevision, EmptyTree, StringComparison.Ordinal))
        {
            var specs = new List<string>();

            foreach (var candidate in targetCandidates)
            {
                if (candidate.Untracked
                    || candidate.Status == "added"
                    || candidate.Kind != FileDiffKind.File
                    || candidate.Binary
                    || candidate.TooLarge
                    || candidate.ContentOmitted)
                {
                    continue;
                }

                // Reading by blob id is about twice as fast as by path. A conflicted file may have no single old blob.
                var spec = tracked.OldBlobs.GetValueOrDefault(candidate.Path) ?? $"{baseRevision}:{candidate.OldPath ?? candidate.Path}";
                candidate.OldBlobSpec = spec;
                specs.Add(spec);
            }

            if (specs.Count > 0)
            {
                var blobs = await GitRunner
                    .CatFileBatchAsync(repo, specs, maxFileBytes, batchBudgetBytes, ct: ct)
                    .ConfigureAwait(false);

                foreach (var candidate in targetCandidates)
                {
                    if (candidate.OldBlobSpec is null || !blobs.TryGetValue(candidate.OldBlobSpec, out var blob))
                    {
                        continue;
                    }

                    if (!blob.Found || !blob.IsBlob)
                    {
                        continue;
                    }

                    if (blob.TooLarge)
                    {
                        candidate.TooLarge = true;
                        candidate.ContentOmitted = true;
                        candidate.NewBytes = null;
                        continue;
                    }

                    if (blob.BudgetExceeded)
                    {
                        candidate.ContentOmitted = true;
                        candidate.NewBytes = null;
                        continue;
                    }

                    if (blob.Content is null)
                    {
                        continue;
                    }

                    if (IsBinaryBytes(blob.Content))
                    {
                        candidate.Binary = true;
                        candidate.NewBytes = null;
                        candidate.OldBytes = null;
                        continue;
                    }

                    candidate.OldBytes = blob.Content;
                }
            }
        }

        long contentUsedBytes = 0;
        var totalAdditions = 0;
        var totalDeletions = 0;
        var files = new List<WorkspaceFileChangeDto>(targetCandidates.Count);

        foreach (var candidate in targetCandidates)
        {
            totalAdditions += candidate.Additions;
            totalDeletions += candidate.Deletions;

            string? oldContent = null;
            string? newContent = null;
            var contentOmitted = false;

            if (candidate.Binary || candidate.Kind != FileDiffKind.File)
            {
                contentOmitted = false;
            }
            else if (!includeContent || candidate.TooLarge || candidate.ContentOmitted)
            {
                contentOmitted = true;
            }
            else
            {
                var decodedOld = candidate.OldBytes is null ? null : DecodeText(candidate.OldBytes);
                var decodedNew = candidate.NewBytes is null ? null : DecodeText(candidate.NewBytes);
                var fileContentBytes = (decodedOld is null ? 0L : Encoding.UTF8.GetByteCount(decodedOld))
                    + (decodedNew is null ? 0L : Encoding.UTF8.GetByteCount(decodedNew));

                if (contentUsedBytes + fileContentBytes <= batchBudgetBytes)
                {
                    contentUsedBytes += fileContentBytes;
                    oldContent = decodedOld;
                    newContent = decodedNew;
                }
                else
                {
                    contentOmitted = true;
                }
            }

            files.Add(new WorkspaceFileChangeDto(
                candidate.Path,
                candidate.OldPath,
                candidate.Status,
                candidate.Kind,
                candidate.Untracked,
                candidate.Staged,
                candidate.Unstaged,
                candidate.Binary,
                candidate.TooLarge,
                contentOmitted,
                candidate.Additions,
                candidate.Deletions,
                oldContent,
                newContent));
        }

        return new WorkspaceChangesDto(
            mode,
            baseLabel,
            mergeBaseSha,
            head.HeadSha,
            generation,
            files.Count,
            totalAdditions,
            totalDeletions,
            batchBudgetBytes,
            contentUsedBytes,
            files);
    }

    private async Task<FileDiff> ComputeFileDiffAsync(
        string repo,
        DiffMode mode,
        string? baseRef,
        string relative,
        bool force,
        CancellationToken ct)
    {
        var generation = _cache.GetGeneration(repo);
        var fullPath = Path.Combine(repo, relative.Replace('/', Path.DirectorySeparatorChar));

        // Always verify untracked status against server-side non-ignored untracked metadata (never trust client flags).
        var untrackedFiles = await GetUntrackedFilesAsync(repo, generation, ct).ConfigureAwait(false);

        if (untrackedFiles.Contains(relative))
        {
            return await DiffUntrackedAsync(repo, relative, fullPath, force, ct).ConfigureAwait(false);
        }

        if (GitRefs.IsNestedRepository(repo, relative))
        {
            var trackedCheck = await GitRunner
                .RunAsync(repo, ["ls-files", "--error-unmatch", "--", relative], readOnly: true, literalPathspecs: true, ct: ct)
                .ConfigureAwait(false);
            return new FileDiff(relative, null, false, false, !trackedCheck.Ok, "", 0, FileDiffKind.NestedRepository);
        }

        if (Directory.Exists(fullPath))
        {
            return new FileDiff(relative, null, false, false, false, "", 0, FileDiffKind.Directory);
        }

        if (!force && File.Exists(fullPath) && new FileInfo(fullPath).Length > MaxFileBytes)
        {
            return new FileDiff(relative, null, false, true, false, "", 0);
        }

        var (baseRevision, _, _) = await ResolveBaseAsync(repo, mode, baseRef, generation, ct).ConfigureAwait(false);
        var renameMap = await GetRenameMapAsync(repo, baseRevision, generation, ct).ConfigureAwait(false);
        renameMap.TryGetValue(relative, out var oldPath);
        string[] pathspec = oldPath is null ? [relative] : [oldPath, relative];

        var patch = await GitRunner
            .RunCheckedAsync(repo, ["diff", "--find-renames", "--no-ext-diff", baseRevision, "--", .. pathspec], "diff_failed", readOnly: true,
                literalPathspecs: true, ct: ct)
            .ConfigureAwait(false);

        var binary = patch.Contains("\nBinary files ", StringComparison.Ordinal) || patch.StartsWith("Binary files ", StringComparison.Ordinal);
        var lines = CountLines(patch);

        var isSymlink = patch.Contains("new file mode 120000", StringComparison.Ordinal)
            || patch.Contains("deleted file mode 120000", StringComparison.Ordinal)
            || patch.Contains("old mode 120000", StringComparison.Ordinal)
            || patch.Contains("new mode 120000", StringComparison.Ordinal);
        var kind = isSymlink ? FileDiffKind.Symlink : FileDiffKind.File;

        if (!force && lines > MaxPatchLines)
        {
            return new FileDiff(relative, oldPath, binary, true, false, "", lines, kind);
        }

        return new FileDiff(relative, oldPath, binary, false, false, binary ? "" : patch, lines, kind);
    }

    private async Task<(string Revision, string Label, string? MergeBase)> ResolveBaseAsync(
        string repo,
        DiffMode mode,
        string? baseRef,
        long generation,
        CancellationToken ct)
    {
        var head = await GetHeadAsync(repo, generation, ct).ConfigureAwait(false);

        if (!head.HasCommits)
        {
            return (EmptyTree, mode == DiffMode.Current ? "HEAD" : baseRef ?? "(no commits)", null);
        }

        if (mode == DiffMode.Current)
        {
            return ("HEAD", "HEAD", null);
        }

        var label = string.IsNullOrWhiteSpace(baseRef)
            ? await GetDefaultBaseAsync(repo, generation, ct).ConfigureAwait(false)
            : baseRef.Trim();

        if (_cache.TryGetMergeBase(repo, label, out var cachedMergeBase))
        {
            return (cachedMergeBase.MergeBaseSha, label, cachedMergeBase.MergeBaseSha);
        }

        var computed = await _cache.CoalesceAsync(repo, "meta:merge-base:" + label, async innerCt =>
        {
            var baseCommit = await GitRefs.ResolveCommitAsync(repo, label, innerCt).ConfigureAwait(false);
            var mergeBase = await GitRunner
                .RunCheckedAsync(repo, ["merge-base", baseCommit, "HEAD"], "no_merge_base", readOnly: true, ct: innerCt)
                .ConfigureAwait(false);

            var sha = mergeBase.Trim();
            _cache.SetMergeBase(repo, generation, label, baseCommit, sha);
            return new WorkspaceGitCache.MergeBaseSnapshot(baseCommit, sha);
        }, ct).ConfigureAwait(false);

        return (computed.MergeBaseSha, label, computed.MergeBaseSha);
    }

    private async Task<WorkspaceGitCache.HeadSnapshot> GetHeadAsync(string repo, long generation, CancellationToken ct)
    {
        if (_cache.TryGetHead(repo, out var cached))
        {
            return cached;
        }

        return await _cache.CoalesceAsync(repo, "meta:head", async innerCt =>
        {
            var headResult = await GitRunner.RunAsync(repo, ["rev-parse", "--verify", "--quiet", "HEAD"], readOnly: true, ct: innerCt).ConfigureAwait(false);
            var hasCommits = headResult.Ok && headResult.Stdout.Trim().Length > 0;
            var sha = hasCommits ? headResult.Stdout.Trim() : null;
            string? branch = null;
            var detached = false;

            if (WorkspaceGitCache.TryReadHeadFromDisk(repo, out var diskBranch, out var diskDetached, out _))
            {
                branch = diskBranch;
                detached = diskDetached;
            }

            _cache.SetHead(repo, generation, branch, detached, sha, hasCommits);
            return new WorkspaceGitCache.HeadSnapshot(branch, detached, sha, hasCommits, null);
        }, ct).ConfigureAwait(false);
    }

    private async Task<string> GetDefaultBaseAsync(string repo, long generation, CancellationToken ct)
    {
        if (_cache.TryGetDefaultBase(repo, out var cached))
        {
            return cached;
        }

        return await _cache.CoalesceAsync(repo, "meta:default-base", async innerCt =>
        {
            var detected = await DetectDefaultBaseAsync(repo, innerCt).ConfigureAwait(false);
            _cache.SetDefaultBase(repo, generation, detected);
            return detected;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Compares tracked files with <paramref name="baseRevision"/> in one Git process and caches the renames.</summary>
    private async Task<TrackedDiff> DiffTrackedAsync(string repo, string baseRevision, long generation, bool withCounts, CancellationToken ct)
    {
        string[] args = withCounts
            ? ["diff", "--raw", "--no-abbrev", "--numstat", "-z", "--find-renames", baseRevision, "--"]
            : ["diff", "--raw", "--no-abbrev", "-z", "--find-renames", baseRevision, "--"];
        var output = await GitRunner.RunCheckedAsync(repo, args, "diff_failed", readOnly: true, ct: ct).ConfigureAwait(false);

        var tracked = ParseRawNumstat(output);
        _cache.SetRenameMap(repo, generation, baseRevision, tracked.Renames);
        return tracked;
    }

    private async Task<IReadOnlyDictionary<string, string>> GetRenameMapAsync(
        string repo,
        string baseRevision,
        long generation,
        CancellationToken ct)
    {
        if (_cache.TryGetRenameMap(repo, baseRevision, out var cached))
        {
            return cached;
        }

        return await _cache.CoalesceAsync(repo, "meta:renames:" + baseRevision, async innerCt =>
        {
            var tracked = await DiffTrackedAsync(repo, baseRevision, generation, withCounts: false, innerCt).ConfigureAwait(false);
            return tracked.Renames;
        }, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlySet<string>> GetUntrackedFilesAsync(string repo, long generation, CancellationToken ct)
    {
        if (_cache.TryGetUntrackedFiles(repo, out var cached))
        {
            return cached;
        }

        return await _cache.CoalesceAsync(repo, "meta:untracked", async innerCt =>
        {
            var output = await GitRunner
                .RunCheckedAsync(repo, ["ls-files", "--others", "--exclude-standard", "-z"], "diff_failed", readOnly: true, ct: innerCt)
                .ConfigureAwait(false);

            var set = output
                .Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.Ordinal);
            _cache.SetUntrackedFiles(repo, generation, set);
            return (IReadOnlySet<string>)set;
        }, ct).ConfigureAwait(false);
    }

    private async Task<(IReadOnlyDictionary<string, WorkspaceGitCache.FileStatusFlags> StatusFlags, IReadOnlySet<string> Untracked)>
        GetStatusFlagsAndUntrackedAsync(string repo, long generation, CancellationToken ct)
    {
        var hasFlags = _cache.TryGetStatusFlags(repo, out var cachedFlags);
        var hasUntracked = _cache.TryGetUntrackedFiles(repo, out var cachedUntracked);

        if (hasFlags && hasUntracked)
        {
            return (cachedFlags, cachedUntracked);
        }

        if (hasFlags)
        {
            var untracked = await GetUntrackedFilesAsync(repo, generation, ct).ConfigureAwait(false);
            return (cachedFlags, untracked);
        }

        if (hasUntracked)
        {
            var flags = await _cache.CoalesceAsync(repo, "meta:status-flags:no-untracked", async innerCt =>
            {
                var output = await GitRunner
                    .RunCheckedAsync(repo, ["status", "--porcelain=v1", "-z", "--untracked-files=no"], "status_failed", readOnly: true, ct: innerCt)
                    .ConfigureAwait(false);
                var (parsedFlags, _) = ParsePorcelainV1Status(output);
                await ClearStatOnlyFlagsAsync(repo, parsedFlags, innerCt).ConfigureAwait(false);
                _cache.SetStatusFlags(repo, generation, parsedFlags);
                return (IReadOnlyDictionary<string, WorkspaceGitCache.FileStatusFlags>)parsedFlags;
            }, ct).ConfigureAwait(false);

            return (flags, cachedUntracked);
        }

        return await _cache.CoalesceAsync(repo, "meta:status-flags:all", async innerCt =>
        {
            var output = await GitRunner
                .RunCheckedAsync(repo, ["status", "--porcelain=v1", "-z", "--untracked-files=all"], "status_failed", readOnly: true, ct: innerCt)
                .ConfigureAwait(false);
            var (parsedFlags, parsedUntracked) = ParsePorcelainV1Status(output);
            await ClearStatOnlyFlagsAsync(repo, parsedFlags, innerCt).ConfigureAwait(false);
            _cache.SetStatusFlags(repo, generation, parsedFlags);
            _cache.SetUntrackedFiles(repo, generation, parsedUntracked);
            return ((IReadOnlyDictionary<string, WorkspaceGitCache.FileStatusFlags>)parsedFlags, (IReadOnlySet<string>)parsedUntracked);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A staged file whose working copy has the same content is not unstaged too. Files that are only unstaged need no check:
    /// without a content change the diff does not list them.
    /// </summary>
    private static async Task ClearStatOnlyFlagsAsync(
        string repo,
        Dictionary<string, WorkspaceGitCache.FileStatusFlags> flags,
        CancellationToken ct)
    {
        var both = flags.Where(f => f.Value is { Staged: true, Unstaged: true }).Select(f => f.Key).ToList();

        if (both.Count == 0 || await GitService.ListWorktreeChangesAsync(repo, ct).ConfigureAwait(false) is not { } changed)
        {
            return;
        }

        foreach (var path in both.Where(path => !changed.Contains(path)))
        {
            flags[path] = flags[path] with { Unstaged = false };
        }
    }

    private static List<string>? NormalizeRequestedPaths(string repo, IReadOnlyList<string>? paths)
    {
        if (paths is null || paths.Count == 0)
        {
            return null;
        }

        var normalized = new List<string>(paths.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var raw in paths)
        {
            // Ignore option-like watcher entries in a batch without dropping its valid paths.
            if (raw.StartsWith('-') && paths.Count > 1)
            {
                continue;
            }

            var relative = GitRefs.NormalizeRelativePath(repo, raw);
            if (seen.Add(relative))
            {
                normalized.Add(relative);
            }
        }

        if (normalized.Count == 0)
        {
            throw new GitOperationException("invalid_path", "No valid paths were supplied.");
        }

        normalized.Sort(StringComparer.Ordinal);
        return normalized;
    }

    private static WorkspaceGitCache.FileStatusFlags LookupStatusFlags(
        IReadOnlyDictionary<string, WorkspaceGitCache.FileStatusFlags> statusFlags,
        string path)
    {
        if (statusFlags.TryGetValue(path, out var exact))
        {
            return exact;
        }

        var trimmed = path.TrimEnd('/');
        if (!string.Equals(trimmed, path, StringComparison.Ordinal) && statusFlags.TryGetValue(trimmed, out var trimmedMatch))
        {
            return trimmedMatch;
        }

        if (statusFlags.TryGetValue(trimmed + "/", out var slashedMatch))
        {
            return slashedMatch;
        }

        return default;
    }

    private static string MapDiffStatusName(char code) => code switch
    {
        'A' => "added",
        'D' => "deleted",
        'R' => "renamed",
        'C' => "copied",
        'U' => "conflicted",
        _ => "modified",
    };

    private static bool IsBinaryBytes(byte[] bytes) =>
        bytes.AsSpan(0, Math.Min(bytes.Length, 8000)).IndexOf((byte)0) >= 0;

    private static string DecodeText(byte[] bytes) =>
        Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static bool IsSymlinkLeafInsideRoot(string repo, string fullPath)
    {
        try
        {
            var rootTrimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo));
            var targetTrimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));

            var rootWithSep = rootTrimmed.EndsWith(Path.DirectorySeparatorChar)
                ? rootTrimmed
                : rootTrimmed + Path.DirectorySeparatorChar;
            if (!targetTrimmed.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var relative = targetTrimmed[rootWithSep.Length..];
            var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            var current = rootTrimmed;

            for (var i = 0; i < segments.Length; i++)
            {
                if (segments[i].Contains(':', StringComparison.Ordinal))
                {
                    return false;
                }

                current = Path.Combine(current, segments[i]);
                var attributes = File.GetAttributes(current);
                var isLast = i == segments.Length - 1;

                if (!isLast && (attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }

                if (isLast)
                {
                    return (attributes & FileAttributes.ReparsePoint) != 0;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static async Task<long> PopulateUntrackedStatsAsync(
        ChangeCandidate candidate,
        string safePath,
        long fileLength,
        long untrackedStatsBytesRead,
        CancellationToken ct)
    {
        var remaining = MaxUntrackedStatsBudgetBytes - untrackedStatsBytesRead;
        if (remaining <= 0 || fileLength > remaining)
        {
            return untrackedStatsBytesRead;
        }

        var (isBinary, lineCount, bytesRead) = await InspectUntrackedStatsAsync(safePath, remaining, ct).ConfigureAwait(false);
        untrackedStatsBytesRead += bytesRead;
        if (isBinary)
        {
            candidate.Binary = true;
            candidate.Additions = 0;
        }
        else
        {
            candidate.Additions = lineCount;
        }

        return untrackedStatsBytesRead;
    }

    private static async Task<(bool IsBinary, int LineCount, long BytesRead)> InspectUntrackedStatsAsync(
        string safePath,
        long maxBytesToRead,
        CancellationToken ct)
    {
        var readLimit = Math.Min(ForcedMaxFileBytes, maxBytesToRead);
        if (readLimit <= 0)
        {
            return (false, 0, 0);
        }

        try
        {
            await using var stream = new FileStream(safePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 16 * 1024, useAsync: true);
            var buffer = new byte[16 * 1024];
            long totalRead = 0;
            var lines = 0;
            byte lastByte = 0;

            while (totalRead < readLimit)
            {
                var toRead = (int)Math.Min(buffer.Length, readLimit - totalRead);
                var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);

                if (read == 0)
                {
                    break;
                }

                if (totalRead < 8000)
                {
                    var checkLen = (int)Math.Min(read, 8000 - totalRead);
                    if (buffer.AsSpan(0, checkLen).IndexOf((byte)0) >= 0)
                    {
                        return (true, 0, totalRead + read);
                    }
                }

                for (var i = 0; i < read; i++)
                {
                    if (buffer[i] == (byte)'\n')
                    {
                        lines++;
                    }
                }

                lastByte = buffer[read - 1];
                totalRead += read;
            }

            if (totalRead > 0 && lastByte != (byte)'\n')
            {
                lines++;
            }

            return (false, lines, totalRead);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, 0, 0);
        }
    }

    internal static (Dictionary<string, WorkspaceGitCache.FileStatusFlags> StatusFlags, HashSet<string> Untracked)
        ParsePorcelainV1Status(string output)
    {
        var flags = new Dictionary<string, WorkspaceGitCache.FileStatusFlags>(StringComparer.Ordinal);
        var untracked = new HashSet<string>(StringComparer.Ordinal);
        var records = output.Split('\0');

        for (var i = 0; i < records.Length; i++)
        {
            var record = records[i];

            if (record.Length < 4 || record[2] != ' ')
            {
                continue;
            }

            var x = record[0];
            var y = record[1];
            var path = record[3..];

            if (x is 'R' or 'C' || y is 'R' or 'C')
            {
                if (i + 1 < records.Length)
                {
                    i++;
                }
            }

            if (x == '?' && y == '?')
            {
                untracked.Add(path);
                continue;
            }

            if (x == '!' && y == '!')
            {
                continue;
            }

            var conflicted = x == 'U' || y == 'U' || (x == 'D' && y == 'D') || (x == 'A' && y == 'A');
            var staged = !conflicted && x != ' ' && x != '?';
            var unstaged = !conflicted && y != ' ' && y != '?';

            flags.TryGetValue(path, out var existing);
            flags[path] = new WorkspaceGitCache.FileStatusFlags(
                existing.Staged || staged,
                existing.Unstaged || unstaged,
                existing.Conflicted || conflicted);
        }

        return (flags, untracked);
    }

    private static async Task<FileDiff> DiffUntrackedAsync(string repo, string relative, string fullPath, bool force, CancellationToken ct)
    {
        if (!PathContainment.TryResolveInsideRoot(repo, fullPath, out var safePath, allowRoot: false))
        {
            throw new GitOperationException("invalid_path", "Paths must stay inside the repository.");
        }

        if (Directory.Exists(safePath))
        {
            var dirKind = GitRefs.HasGitMarker(safePath) ? FileDiffKind.NestedRepository : FileDiffKind.Directory;
            return new FileDiff(relative, null, false, false, true, "", 0, dirKind);
        }

        var info = new FileInfo(safePath);

        if (!info.Exists)
        {
            return new FileDiff(relative, null, false, false, true, "", 0);
        }

        var maxBytes = force ? ForcedMaxFileBytes : MaxFileBytes;

        if (info.Length > maxBytes)
        {
            return new FileDiff(relative, null, false, true, true, "", 0);
        }

        var bytes = await File.ReadAllBytesAsync(safePath, ct).ConfigureAwait(false);

        if (bytes.AsSpan(0, Math.Min(bytes.Length, 8000)).IndexOf((byte)0) >= 0)
        {
            return new FileDiff(relative, null, true, false, true, "", 0);
        }

        var text = Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal);
        var hasTrailingNewline = text.EndsWith('\n');
        var body = hasTrailingNewline ? text[..^1] : text;
        var lines = text.Length == 0 ? [] : body.Split('\n');

        if (!force && lines.Length > MaxPatchLines)
        {
            return new FileDiff(relative, null, false, true, true, "", lines.Length);
        }

        var sb = new StringBuilder();
        sb.Append("--- /dev/null\n");
        sb.Append("+++ b/").Append(relative).Append('\n');

        if (lines.Length > 0)
        {
            sb.Append("@@ -0,0 +1,").Append(lines.Length).Append(" @@\n");

            foreach (var line in lines)
            {
                sb.Append('+').Append(line).Append('\n');
            }

            if (!hasTrailingNewline)
            {
                sb.Append("\\ No newline at end of file\n");
            }
        }

        var patch = sb.ToString();
        return new FileDiff(relative, null, false, false, true, patch, CountLines(patch));
    }

    /// <summary>Tracked changes. <paramref name="Renames"/> and <paramref name="OldBlobs"/> are keyed by the new path.</summary>
    internal sealed record TrackedDiff(
        IReadOnlyList<DiffFile> Files,
        IReadOnlyDictionary<string, string> Renames,
        IReadOnlyDictionary<string, string> OldBlobs);

    /// <summary>
    /// Raw records come first: ":oldmode newmode oldblob newblob M\0path\0", or "... R100\0old\0new\0" for renames and copies.
    /// The numstat records follow.
    /// </summary>
    internal static TrackedDiff ParseRawNumstat(string output)
    {
        var parts = output.Split('\0');
        var codes = new Dictionary<string, char>(StringComparer.Ordinal);
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        var oldBlobs = new Dictionary<string, string>(StringComparer.Ordinal);
        var i = 0;

        while (i + 1 < parts.Length && parts[i].StartsWith(':'))
        {
            var fields = parts[i].Split(' ');
            var code = fields[4][0];
            var isPair = code is 'R' or 'C';
            var path = parts[isPair ? i + 2 : i + 1];
            codes[path] = code;

            if (code == 'R')
            {
                renames[path] = parts[i + 1];
            }

            // Git writes an all-zero id when there is no old version.
            if (fields[2].AsSpan().ContainsAnyExcept('0'))
            {
                oldBlobs[path] = fields[2];
            }

            i += isPair ? 3 : 2;
        }

        var files = ParseNumstat(parts.AsSpan(i));

        for (var f = 0; f < files.Count; f++)
        {
            files[f] = files[f] with { Status = codes.GetValueOrDefault(files[f].Path, files[f].Status) };
        }

        return new TrackedDiff(files, renames, oldBlobs);
    }

    /// <summary>numstat -z: "add\tdel\tpath\0" or, for renames, "add\tdel\t\0old\0new\0". Binary files use "-".</summary>
    private static List<DiffFile> ParseNumstat(ReadOnlySpan<string> parts)
    {
        var files = new List<DiffFile>();

        for (var i = 0; i < parts.Length; i++)
        {
            var record = parts[i];

            if (record.Length == 0)
            {
                continue;
            }

            var fields = record.Split('\t', 3);

            if (fields.Length < 3)
            {
                continue;
            }

            var binary = fields[0] == "-";
            _ = int.TryParse(fields[0], out var added);
            _ = int.TryParse(fields[1], out var deleted);

            if (fields[2].Length == 0 && i + 2 < parts.Length)
            {
                var oldPath = parts[++i];
                var newPath = parts[++i];
                files.Add(new DiffFile(newPath, oldPath, 'R', added, deleted, binary));
            }
            else
            {
                files.Add(new DiffFile(fields[2], null, 'M', added, deleted, binary));
            }
        }

        return files;
    }

    /// <summary>
    /// Computes lightweight working-tree diff stats (<c>filesChanged</c>, <c>linesAdded</c>, <c>linesRemoved</c>)
    /// via <c>git diff --numstat</c> plus non-ignored untracked files without touching <see cref="WorkspaceGitCache"/>
    /// or D6 workspace fingerprinting.
    /// </summary>
    internal static async Task<LightweightDiffStats?> ComputeLightweightDiffStatsAsync(string repoPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoPath)
            || !Directory.Exists(repoPath)
            || !WorkspaceGitCache.TryResolveGitDirs(repoPath, out _, out _))
        {
            return null;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(LightweightStatsTimeout);
        var token = timeoutCts.Token;

        var numstatResult = await GitRunner
            .RunAsync(repoPath, ["diff", "--numstat", "-z", "HEAD", "--"], readOnly: true, ct: token)
            .ConfigureAwait(false);

        if (!numstatResult.Ok)
        {
            var headCheck = await GitRunner
                .RunAsync(repoPath, ["rev-parse", "--verify", "--quiet", "HEAD"], readOnly: true, ct: token)
                .ConfigureAwait(false);

            if (!headCheck.Ok)
            {
                numstatResult = await GitRunner
                    .RunAsync(repoPath, ["diff", "--numstat", "-z", EmptyTree, "--"], readOnly: true, ct: token)
                    .ConfigureAwait(false);
            }
        }

        if (!numstatResult.Ok)
        {
            return null;
        }

        var tracked = ParseNumstat(numstatResult.Stdout.Split('\0'));
        var filesChanged = tracked.Count;
        var linesAdded = 0;
        var linesRemoved = 0;

        foreach (var file in tracked)
        {
            linesAdded += file.Additions;
            linesRemoved += file.Deletions;
        }

        var untrackedResult = await GitRunner
            .RunAsync(repoPath, ["ls-files", "--others", "--exclude-standard", "-z"], readOnly: true, ct: token)
            .ConfigureAwait(false);

        if (untrackedResult.Ok && untrackedResult.Stdout.Length > 0)
        {
            // A nested repository is listed as one untracked folder; it has its own history, so it is not a changed file.
            var untracked = untrackedResult.Stdout
                .Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Where(path => !GitRefs.IsNestedRepository(repoPath, path))
                .ToArray();
            filesChanged += untracked.Length;

            var scannedFiles = 0;
            long scannedBytes = 0;

            foreach (var relative in untracked)
            {
                if (scannedFiles >= MaxUntrackedFilesForLineCount || scannedBytes >= MaxTotalUntrackedBytesForLineCount)
                {
                    break;
                }

                var candidate = Path.Combine(repoPath, relative.Replace('/', Path.DirectorySeparatorChar));
                if (!PathContainment.TryResolveInsideRoot(repoPath, candidate, out var safePath, allowRoot: false)
                    || Directory.Exists(safePath))
                {
                    continue;
                }

                try
                {
                    var info = new FileInfo(safePath);
                    if (!info.Exists || info.Length == 0 || info.Length > MaxUntrackedFileBytesForLineCount)
                    {
                        continue;
                    }

                    if (scannedBytes + info.Length > MaxTotalUntrackedBytesForLineCount)
                    {
                        continue;
                    }

                    var bytes = await File.ReadAllBytesAsync(safePath, token).ConfigureAwait(false);
                    scannedFiles++;
                    scannedBytes += bytes.Length;

                    if (bytes.AsSpan(0, Math.Min(bytes.Length, 4096)).IndexOf((byte)0) >= 0)
                    {
                        continue;
                    }

                    linesAdded += CountLogicalLines(bytes);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Skip unreadable transient untracked files.
                }
            }
        }

        return new LightweightDiffStats(filesChanged, linesAdded, linesRemoved);
    }

    private static int CountLogicalLines(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return 0;
        }

        var lines = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == (byte)'\n')
            {
                lines++;
            }
        }

        if (bytes[^1] != (byte)'\n')
        {
            lines++;
        }

        return lines;
    }

    private static int CountLines(string text)
    {
        var count = 0;

        foreach (var ch in text)
        {
            if (ch == '\n')
            {
                count++;
            }
        }

        return count;
    }
}
