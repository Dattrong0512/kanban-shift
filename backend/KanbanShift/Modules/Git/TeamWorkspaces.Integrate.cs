using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Modules.Git;

/// <summary>
/// D38: merges results. The merge is made of commits first, so no file is touched until it is complete. The files are then written with
/// <c>read-tree -m -u</c> and a private index: unlike <c>git apply</c>, it changes nothing else when a program holds one of them.
/// </summary>
internal sealed partial class TeamWorkspaces
{
    private const int WriteAttempts = 5;

    /// <summary>Windows allows about 32,000 characters for a command.</summary>
    private const int ArgumentLimit = 20_000;

    /// <summary>The user's settings must not change what a merge gives: other markers, or a conflict because of line endings.</summary>
    private static readonly string[] MergeSettings =
        ["-c", "merge.conflictStyle=merge", "-c", "merge.renormalize=true", "-c", "merge.directoryRenames=conflict"];

    private static readonly byte[] Marker = [.. "<<<<<<< "u8, .. System.Text.Encoding.ASCII.GetBytes(TeamGitNames.RefPrefix)];

    public Task<CombinedResult> CombineAsync(string repoPath, string runId, int position, string snapshotCommit, IReadOnlyList<string> resultCommits,
        CancellationToken ct = default) => WrapAsync(async () =>
    {
        Start(runId);
        var (commit, conflicts) = await MergeAllAsync(repoPath, runId, TeamGitNames.RunRefs(runId) + "base-" + position, snapshotCommit, snapshotCommit,
            resultCommits, ct).ConfigureAwait(false);
        return new CombinedResult(commit, Sorted(conflicts));
    });

    public Task<IntegrationResult> IntegrateAsync(string workspacePath, string runId, string snapshotCommit, IReadOnlyList<string> resultCommits,
        CancellationToken ct = default) => WrapAsync(async () =>
    {
        Start(runId);
        var (before, merged, conflicts) = await PrepareAsync(workspacePath, runId, snapshotCommit, resultCommits, ct).ConfigureAwait(false);
        var paths = new HashSet<string>(conflicts, StringComparer.Ordinal);
        try
        {
            await WriteAsync(workspacePath, runId, before, merged, paths, ct).ConfigureAwait(false);
        }
        finally
        {
            cache.Invalidate(workspacePath);
        }

        var files = (await DiffAsync(workspacePath, before, merged, ct: CancellationToken.None).ConfigureAwait(false)).Select(c => c.Path);
        return new IntegrationResult([.. files.Where(f => !paths.Contains(LeftOut + f)).Order(StringComparer.Ordinal)],
            Sorted(paths.Select(p => p.TrimStart('\0'))));
    });

    public Task<IReadOnlyList<string>> UnresolvedAsync(string workspacePath, IReadOnlyList<string> paths, CancellationToken ct = default) =>
        WrapAsync<IReadOnlyList<string>>(async () =>
        {
            var unresolved = new List<string>();
            foreach (var path in paths)
            {
                if (PathContainment.TryResolveInsideRoot(workspacePath, path, out var full, allowRoot: false) && File.Exists(full)
                    && await HasMarkerAsync(full, ct).ConfigureAwait(false))
                {
                    unresolved.Add(path);
                }
            }

            return unresolved;
        });

    /// <summary>The state before the merge and the merge itself. A second call finds both, because the files may be half written since the first.</summary>
    private async Task<(string Before, string Merged, IReadOnlyCollection<string> Conflicts)> PrepareAsync(string workspacePath, string runId,
        string snapshotCommit, IReadOnlyList<string> results, CancellationToken ct)
    {
        var refs = TeamGitNames.RunRefs(runId);
        var known = (await RefsAsync(workspacePath, refs, ct).ConfigureAwait(false)).ToDictionary(r => r.Name, r => r.Commit, StringComparer.Ordinal);
        var note = "KanbanShift merge " + string.Join(' ', results);
        if (known.TryGetValue(refs + "before", out var before) && known.TryGetValue(TeamGitNames.MergedRef(runId), out var merged))
        {
            var message = (await GitRunner.RunCheckedAsync(workspacePath, ["log", "-1", "--format=%B", merged], "merge_failed", readOnly: true, ct: ct)
                .ConfigureAwait(false)).ReplaceLineEndings("\n").Split("\n\n", 2);
            if (message[0].Trim() == note)
            {
                return (before, merged, message.Length > 1 ? message[1].Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : []);
            }
        }

        var tree = await TreeAsync(workspacePath, ct).ConfigureAwait(false);
        before = await CommitAsync(workspacePath, tree, [snapshotCommit], $"KanbanShift before {runId}", ct).ConfigureAwait(false);
        await SetRefAsync(workspacePath, refs + "before", before, ct).ConfigureAwait(false);
        var (all, conflicts) = await MergeAllAsync(workspacePath, runId, refs + "current", snapshotCommit, before, results, ct).ConfigureAwait(false);
        merged = await CommitAsync(workspacePath, all + "^{tree}", [all], note + "\n\n" + string.Join('\n', Sorted(conflicts)), ct).ConfigureAwait(false);
        await SetRefAsync(workspacePath, TeamGitNames.MergedRef(runId), merged, ct).ConfigureAwait(false);
        return (before, merged, conflicts);
    }

    /// <summary>Merges the results one after the other into <paramref name="start"/>. The label ref names our side in the markers.</summary>
    private static async Task<(string Commit, HashSet<string> Conflicts)> MergeAllAsync(string repo, string runId, string label, string snapshotCommit,
        string start, IReadOnlyList<string> results, CancellationToken ct)
    {
        var names = (await RefsAsync(repo, TeamGitNames.RefPrefix + "runs/", ct).ConfigureAwait(false))
            .Where(r => r.Name.Contains("/worker-", StringComparison.Ordinal)).GroupBy(r => r.Commit).ToDictionary(g => g.Key, g => g.First().Name);
        var conflicts = new HashSet<string>(StringComparer.Ordinal);
        var current = start;
        foreach (var result in results)
        {
            if (!(await GitRunner.RunAsync(repo, ["merge-base", "--is-ancestor", snapshotCommit, result], readOnly: true, ct: ct).ConfigureAwait(false)).Ok)
            {
                throw new GitOperationException("stale_result", "The result of an agent does not start at the snapshot of this run.", result);
            }

            await SetRefAsync(repo, label, current, ct).ConfigureAwait(false);
            var (tree, paths) = await MergeAsync(repo, label, names.GetValueOrDefault(result, result), ct).ConfigureAwait(false);
            conflicts.UnionWith(paths);
            current = await CommitAsync(repo, tree, [current, result], $"KanbanShift merge {runId}", ct).ConfigureAwait(false);
        }

        await SetRefAsync(repo, label, current, ct).ConfigureAwait(false);
        return (current, conflicts);
    }

    /// <summary>
    /// Exit code 1 means conflicts, but also an unknown commit, so the answer must start with a tree. Then come the conflicted paths, up to an
    /// empty field.
    /// </summary>
    private static async Task<(string Tree, IReadOnlyList<string> Conflicts)> MergeAsync(string repo, string ours, string theirs, CancellationToken ct)
    {
        var merge = await GitRunner.RunAsync(repo, [.. MergeSettings, "merge-tree", "--write-tree", "-z", "--name-only", "--messages", ours, theirs],
            GitRunner.NetworkTimeout, ct: ct).ConfigureAwait(false);
        var fields = merge.Stdout.Split('\0');
        if (merge.ExitCode is not (0 or 1) || !GitService.IsHexOid(fields[0]))
        {
            var old = merge.Stderr.Contains("usage: git merge-tree", StringComparison.Ordinal);
            throw new GitOperationException("merge_failed", old ? "Agent teams need Git 2.38 or newer. Update Git and try again." : merge.Message, merge.Stderr);
        }

        return (fields[0], merge.ExitCode == 0 ? [] : [.. fields.Skip(1).TakeWhile(f => f.Length > 0)]);
    }

    /// <summary>Writes the merge into the folder. Edits made meanwhile are merged too, and what an earlier try already wrote is not written again.</summary>
    private async Task WriteAsync(string workspacePath, string runId, string before, string merged, HashSet<string> conflicts, CancellationToken ct)
    {
        var problem = "";
        var written = false;
        for (var attempt = 0; attempt < WriteAttempts; attempt++)
        {
            // Once the first file has changed, the work is finished or taken back, also when the user stops the run.
            var token = written ? CancellationToken.None : ct;
            if (attempt > 0)
            {
                await Task.Delay(200 << attempt, token).ConfigureAwait(false);
            }

            var step = await fingerprints.WithIndexAsync(workspacePath, async (tree, environment, stop) =>
            {
                var here = await CommitAsync(workspacePath, tree, [before], $"KanbanShift files {runId}", stop).ConfigureAwait(false);
                var label = TeamGitNames.RunRefs(runId) + "current";
                await SetRefAsync(workspacePath, label, here, stop).ConfigureAwait(false);
                var (wanted, late) = await MergeAsync(workspacePath, label, TeamGitNames.MergedRef(runId), stop).ConfigureAwait(false);
                conflicts.UnionWith(late);
                var (target, leftOut) = await WithoutUnwritableAsync(workspacePath, tree, wanted, environment, stop).ConfigureAwait(false);
                conflicts.UnionWith(leftOut.SelectMany(p => new[] { p, LeftOut + p }));
                if (target == tree)
                {
                    return null;
                }

                written = true;
                var failed = await ReadTreeAsync(workspacePath, tree, target, environment).ConfigureAwait(false);
                return failed ?? await DifferenceAsync(workspacePath, target, environment).ConfigureAwait(false);
            }, token).ConfigureAwait(false);

            if (step is null)
            {
                return;
            }

            problem = step;
        }

        await GoBackAsync(workspacePath, runId, before, merged, problem).ConfigureAwait(false);
        throw new GitOperationException("integrate_failed",
            "The files of the agents could not be written. Close programs that use files of this folder, then try again.", problem);
    }

    /// <summary>Null when Git wrote every file. <c>checkout.workers=1</c>, because parallel writing deletes all files first.</summary>
    private static async Task<string?> ReadTreeAsync(string folder, string from, string to, IReadOnlyDictionary<string, string> environment)
    {
        var result = await GitRunner.RunAsync(folder, ["-c", "checkout.workers=1", "read-tree", "-m", "-u", "--no-recurse-submodules", from, to],
            GitRunner.HookTimeout, environment, writesFiles: true, ct: CancellationToken.None).ConfigureAwait(false);
        return result.Ok ? null : result.Stderr.Length > 0 ? result.Stderr : result.Message;
    }

    /// <summary>What on disk differs from the written tree, apart from what Git or the file system changes by itself; null when nothing does.</summary>
    private static async Task<string?> DifferenceAsync(string folder, string target, IReadOnlyDictionary<string, string> environment)
    {
        var now = await FingerprintService.AddAllAsync(folder, environment, CancellationToken.None).ConfigureAwait(false);
        if (now == target)
        {
            return null;
        }

        var ignoreEndings = (await GitRunner.RunCheckedAsync(folder, ["diff-tree", "-r", "-z", "--numstat", "--no-renames", "--ignore-cr-at-eol", target, now],
            "diff_failed", GitRunner.NetworkTimeout, readOnly: true, ct: CancellationToken.None).ConfigureAwait(false))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t', 3)).Where(p => p is [not "0", ..] or [_, not "0", ..])
            .Select(p => p[^1]).ToHashSet(StringComparer.Ordinal);
        var different = (await DiffAsync(folder, target, now, CancellationToken.None).ConfigureAwait(false)).Where(c => c.Status switch
        {
            // A file the user made meanwhile, or a name that only differs in case.
            'A' => false,
            // Still there, but ignored by a rule that came with the merge.
            'D' => !Path.Exists(Path.Combine(folder, c.Path)),
            _ => c.OldBlob != c.NewBlob && ignoreEndings.Contains(c.Path),
        }).Select(c => c.Path).ToList();
        return different.Count == 0 ? null : string.Join('\n', different);
    }

    /// <summary>Takes back what was written and keeps edits of the user. Without a clean way back the folder stays, and the merge stays in its ref.</summary>
    private async Task GoBackAsync(string workspacePath, string runId, string before, string merged, string problem)
    {
        for (var attempt = 0; attempt < WriteAttempts; attempt++)
        {
            await Task.Delay(100 << attempt).ConfigureAwait(false);
            var done = await fingerprints.WithIndexAsync(workspacePath, async (tree, environment, _) =>
            {
                var none = CancellationToken.None;
                var here = await CommitAsync(workspacePath, tree, [merged], $"KanbanShift files {runId}", none).ConfigureAwait(false);
                var old = await CommitAsync(workspacePath, before + "^{tree}", [merged], $"KanbanShift back {runId}", none).ConfigureAwait(false);
                var (target, conflicts) = await MergeAsync(workspacePath, here, old, none).ConfigureAwait(false);
                if (conflicts.Count > 0)
                {
                    throw new GitOperationException("integrate_failed",
                        "The files of the agents could only be written in part, and files changed meanwhile. Check the changes of this ticket.",
                        problem + "\n" + string.Join('\n', conflicts));
                }

                return target == tree || await ReadTreeAsync(workspacePath, tree, target, environment).ConfigureAwait(false) is null;
            }).ConfigureAwait(false);
            if (done)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Takes paths out of the wanted tree that this folder cannot hold: Git would overwrite an ignored file of the user without a word, write through
    /// a link, or lose one of two names that differ only in case.
    /// </summary>
    private static async Task<(string Tree, List<string> LeftOut)> WithoutUnwritableAsync(string folder, string from, string wanted,
        IReadOnlyDictionary<string, string> environment, CancellationToken ct)
    {
        var changes = from == wanted ? [] : await DiffAsync(folder, from, wanted, ct).ConfigureAwait(false);
        var removed = changes.Where(c => c.Status == 'D').Select(c => c.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var taken = await NamesAsync(folder, wanted, changes, ct).ConfigureAwait(false);
        var bad = changes.Where(c => !CanWrite(folder, c, removed, taken)).ToList();
        if (bad.Count == 0)
        {
            return (wanted, []);
        }

        // A file that moved to such a name stays where it was, so its content is not lost.
        var names = bad.Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        var moved = (await DiffAsync(folder, from, wanted, ct, renames: true).ConfigureAwait(false))
            .Where(c => c.Status == 'R' && names.Contains(c.Path)).Select(c => c.OldPath).ToHashSet(StringComparer.Ordinal);
        var restore = changes.Where(c => (c.Status != 'A' && names.Contains(c.Path)) || (c.Status == 'D' && moved.Contains(c.Path))).ToList();

        var index = environment["GIT_INDEX_FILE"] + "-ks-fp-clean";
        var own = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = index };
        try
        {
            await GitRunner.RunCheckedAsync(folder, ["read-tree", wanted], "merge_failed", environment: own, ct: ct).ConfigureAwait(false);
            foreach (var part in Parts(bad.Where(c => c.Status == 'A').Select(c => c.Path)))
            {
                await GitRunner.RunCheckedAsync(folder, ["update-index", "--force-remove", "--", .. part], "merge_failed", environment: own, ct: ct)
                    .ConfigureAwait(false);
            }

            foreach (var part in Parts(restore.Select(c => $"{c.OldMode},{c.OldBlob},{c.Path}")))
            {
                await GitRunner.RunCheckedAsync(folder, ["update-index", "--add", "--replace", .. part.SelectMany(p => new[] { "--cacheinfo", p })],
                    "merge_failed", environment: own, ct: ct).ConfigureAwait(false);
            }

            var tree = await GitRunner.RunCheckedAsync(folder, ["write-tree"], "merge_failed", environment: own, ct: ct).ConfigureAwait(false);
            return (tree.Trim(), [.. names.Union(restore.Select(c => c.Path)).Order(StringComparer.Ordinal)]);
        }
        finally
        {
            File.Delete(index);
        }
    }

    /// <summary>All names of the tree without case, each with the one that may be written; null when the file system tells them apart.</summary>
    private static async Task<Dictionary<string, string>?> NamesAsync(string folder, string tree, List<TestChangeService.Entry> changes, CancellationToken ct)
    {
        var added = changes.Where(c => c.Status == 'A').Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        if (added.Count == 0
            || (await GitRunner.RunAsync(folder, ["config", "--type=bool", "core.ignorecase"], readOnly: true, ct: ct).ConfigureAwait(false)).Stdout.Trim() != "true")
        {
            return null;
        }

        var all = (await GitRunner.RunCheckedAsync(folder, ["ls-tree", "-r", "-z", "--name-only", tree], "merge_failed", GitRunner.NetworkTimeout, readOnly: true, ct: ct)
            .ConfigureAwait(false)).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in all.OrderBy(added.Contains).ThenBy(n => n, StringComparer.Ordinal))
        {
            names.TryAdd(name, name);
        }

        return names;
    }

    private static bool CanWrite(string folder, TestChangeService.Entry change, HashSet<string> removed, Dictionary<string, string>? names)
    {
        var parent = change.Path.LastIndexOf('/');
        if (parent > 0 && !PathContainment.TryResolveInsideRoot(folder, change.Path[..parent], out _))
        {
            return false;
        }

        if (change.Status != 'A')
        {
            return true;
        }

        if (change.NewMode == RepositoryMode || (names is not null && names[change.Path] != change.Path))
        {
            return false;
        }

        for (var end = parent; end > 0; end = change.Path.LastIndexOf('/', end - 1))
        {
            if (!removed.Contains(change.Path[..end]) && File.Exists(Path.Combine(folder, change.Path[..end])))
            {
                return false;
            }
        }

        var full = Path.Combine(folder, change.Path);
        if (Directory.Exists(full))
        {
            var files = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            return new DirectoryInfo(full).LinkTarget is null
                && Directory.EnumerateFiles(full, "*", files).All(f => removed.Contains(Path.GetRelativePath(folder, f).Replace('\\', '/')));
        }

        return !File.Exists(full) || removed.Contains(change.Path);
    }

    private static IEnumerable<List<string>> Parts(IEnumerable<string> values)
    {
        var part = new List<string>();
        var length = 0;
        foreach (var value in values)
        {
            length += value.Length + 16;
            if (length > ArgumentLimit && part.Count > 0)
            {
                yield return part;
                part = [];
                length = value.Length + 16;
            }

            part.Add(value);
        }

        if (part.Count > 0)
        {
            yield return part;
        }
    }

    /// <summary>Looks for the start of our markers at the start of a line, piece by piece. Git never writes markers into a binary file.</summary>
    private static async Task<bool> HasMarkerAsync(string file, CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, useAsync: true);
            var buffer = new byte[64 * 1024];
            var kept = 0;
            var first = true;
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(kept), ct).ConfigureAwait(false);
                var length = kept + read;
                if (first && buffer.AsSpan(0, Math.Min(length, 8000)).Contains((byte)0))
                {
                    return false;
                }

                if (first && buffer.AsSpan(0, length).StartsWith(Marker))
                {
                    return true;
                }

                first = false;
                for (var at = 0; at < length;)
                {
                    var next = buffer.AsSpan(at, length - at).IndexOf((byte)'\n');
                    if (next < 0)
                    {
                        break;
                    }

                    at += next + 1;
                    if (buffer.AsSpan(at, length - at).StartsWith(Marker))
                    {
                        return true;
                    }
                }

                if (read == 0)
                {
                    return false;
                }

                kept = Math.Min(length, Marker.Length + 1);
                buffer.AsSpan(length - kept, kept).CopyTo(buffer);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Deleted meanwhile, or not readable: another check finds a file that nobody can read.
            return false;
        }
    }

    /// <summary>Marks a path in the set of conflicts that was not written at all. No path contains this character.</summary>
    private const string LeftOut = "\0";

    private static IReadOnlyList<string> Sorted(IEnumerable<string> paths) => [.. paths.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
}
