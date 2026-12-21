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

        foreach (var candidate in new[] { "main", "master", "origin/main", "origin/master" })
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

        var numstat = await GitRunner
            .RunCheckedAsync(repo, ["diff", "--numstat", "-z", "--find-renames", baseRevision, "--"], "diff_failed", readOnly: true, ct: ct)
            .ConfigureAwait(false);

        var nameStatus = await GitRunner
            .RunCheckedAsync(repo, ["diff", "--name-status", "-z", "--find-renames", baseRevision, "--"], "diff_failed", readOnly: true, ct: ct)
            .ConfigureAwait(false);

        var renameMap = ParseRenameMap(nameStatus);
        _cache.SetRenameMap(repo, generation, baseRevision, renameMap);

        var untrackedSet = await GetUntrackedFilesAsync(repo, generation, ct).ConfigureAwait(false);
        var untracked = untrackedSet.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        var statuses = ParseNameStatus(nameStatus);
        var files = ParseNumstat(numstat)
            .Select(f => f with { Status = statuses.TryGetValue(f.Path, out var s) ? s : 'M' })
            .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new DiffSummary(mode, label, mergeBase, files, untracked);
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
            var summary = await GitRunner
                .RunCheckedAsync(repo, ["diff", "--name-status", "-z", "--find-renames", baseRevision, "--"], "diff_failed", readOnly: true, ct: innerCt)
                .ConfigureAwait(false);

            var map = ParseRenameMap(summary);
            _cache.SetRenameMap(repo, generation, baseRevision, map);
            return map;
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

    /// <summary>numstat -z: "add\tdel\tpath\0" or, for renames, "add\tdel\t\0old\0new\0". Binary files use "-".</summary>
    internal static List<DiffFile> ParseNumstat(string output)
    {
        var files = new List<DiffFile>();
        var parts = output.Split('\0');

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

    /// <summary>name-status -z: "M\0path\0" or "R100\0old\0new\0". Keyed by the new path.</summary>
    internal static Dictionary<string, char> ParseNameStatus(string output)
    {
        var map = new Dictionary<string, char>(StringComparer.Ordinal);
        var parts = output.Split('\0');

        for (var i = 0; i + 1 < parts.Length; i++)
        {
            var code = parts[i];

            if (code.Length == 0)
            {
                continue;
            }

            if (code[0] is 'R' or 'C' && i + 2 < parts.Length)
            {
                map[parts[i + 2]] = code[0];
                i += 2;
            }
            else
            {
                map[parts[i + 1]] = code[0];
                i += 1;
            }
        }

        return map;
    }

    internal static Dictionary<string, string> ParseRenameMap(string nameStatus)
    {
        // `-z` records are STATUS\0PATH\0 or, for renames/copies, STATUS\0OLD\0NEW\0; a path starting with "R" is not a status.
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var parts = nameStatus.Split('\0');
        var i = 0;

        while (i < parts.Length && parts[i].Length > 0)
        {
            var status = parts[i];
            var pair = status[0] is 'R' or 'C';

            if (pair && i + 2 < parts.Length && status[0] == 'R')
            {
                map[parts[i + 2]] = parts[i + 1];
            }

            i += pair ? 3 : 2;
        }

        return map;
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

        var tracked = ParseNumstat(numstatResult.Stdout);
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
            var untracked = untrackedResult.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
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
