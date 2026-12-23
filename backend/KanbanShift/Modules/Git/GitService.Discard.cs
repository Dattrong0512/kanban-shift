using KanbanShift.Infrastructure.Windows;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Modules.Git;

/// <summary>Undoing edits, only on explicit user action (D26).</summary>
internal sealed partial class GitService
{
    /// <summary>Windows accepts about 32,000 characters per command line.</summary>
    private const int MaxPathCharacters = 20_000;

    /// <summary>Moves files to the Recycle Bin and returns the ones that stayed. Tests replace it to keep the user's bin clean.</summary>
    internal Func<IReadOnlyList<string>, Task<IReadOnlyList<string>>> Recycle { get; set; } = RecycleBin.MoveAsync;

    /// <summary>
    /// Restores tracked files from the index, so staged changes stay, and moves untracked files to the Recycle Bin.
    /// Nothing changes unless every path is an unstaged or untracked file of this checkout now.
    /// With <paramref name="includeStaged"/> the files go back to the last commit: staged changes are unstaged first, and then undone too.
    /// </summary>
    public async Task DiscardAsync(string repo, IReadOnlyList<string> paths, bool includeStaged = false, CancellationToken ct = default)
    {
        if (paths.Count == 0)
        {
            throw new GitOperationException("nothing_selected", "Select at least one file to discard.");
        }

        _cache.Invalidate(repo);
        var status = await GetStatusAsync(repo, ct).ConfigureAwait(false);
        var changes = status.Files.ToLookup(f => f.Path, StringComparer.Ordinal);
        var tracked = new List<string>();
        var untracked = new List<string>();
        IEnumerable<string> relative = paths.Select(p => GitRefs.NormalizeRelativePath(repo, p)).Distinct(StringComparer.Ordinal).ToList();

        if (includeStaged)
        {
            foreach (var path in relative)
            {
                RequireChanged(repo, path, changes[path]);
            }

            var staged = relative.Where(p => changes[p].Any(f => f.Kind == FileChangeKind.Staged)).ToList();

            if (staged.Count > 0)
            {
                // A rename has two names, and both have to go back.
                relative = relative.Union(ExpandUnstageRenamePaths(repo, status, staged), StringComparer.Ordinal).ToList();
                status = await UnstageAsync(repo, staged, ct).ConfigureAwait(false);
                changes = status.Files.ToLookup(f => f.Path, StringComparer.Ordinal);
                // Git no longer lists a file whose staged and later edits cancel each other out.
                relative = relative.Where(p => changes.Contains(p));
            }
        }

        foreach (var path in relative)
        {
            (RequireDiscardable(repo, path, changes[path]) ? untracked : tracked).Add(path);
        }

        try
        {
            // Git first: it can refuse because of a lock, and then nothing has changed yet.
            foreach (var batch in Batches(tracked))
            {
                await GitRunner
                    .RunCheckedAsync(repo, ["restore", "--worktree", "--", .. batch], "discard_failed", literalPathspecs: true, ct: ct)
                    .ConfigureAwait(false);
            }

            if (untracked.Count > 0)
            {
                await RecycleAsync(repo, untracked).ConfigureAwait(false);
            }
        }
        finally
        {
            _cache.Invalidate(repo);
        }
    }

    /// <summary>Throws for a file that is not changed at all, and for repositories and conflicts, which discarding never touches.</summary>
    private static void RequireChanged(string repo, string path, IEnumerable<FileChange> changes)
    {
        if (GitRefs.IsInsideNestedRepository(repo, path) || changes.Any(f => f.Submodule))
        {
            throw new GitOperationException("nested_repository", $"'{path}' is a separate Git repository. Discard its changes there.");
        }

        if (changes.Any(f => f.Kind == FileChangeKind.Conflicted))
        {
            throw new GitOperationException("conflicted", $"'{path}' has a merge conflict. Resolve it first.");
        }

        if (!changes.Any())
        {
            throw new GitOperationException("not_changed", $"'{path}' has no changes now. Refresh and try again.");
        }
    }

    /// <summary>True for an untracked file, false for a tracked one. Throws for everything that must not be touched.</summary>
    private static bool RequireDiscardable(string repo, string path, IEnumerable<FileChange> changes)
    {
        RequireChanged(repo, path, changes);
        var change = changes.FirstOrDefault(f => f.Kind is FileChangeKind.Unstaged or FileChangeKind.Untracked)
            ?? throw new GitOperationException("not_changed", $"'{path}' has no unstaged changes now. Refresh and try again.");
        var full = Path.Combine(repo, path);

        if (change.Kind == FileChangeKind.Untracked)
        {
            return File.Exists(full)
                ? true
                : throw new GitOperationException("not_changed", $"'{path}' is not a file now. Refresh and try again.");
        }

        if (change.WorktreeStatus is not ('M' or 'D' or 'T'))
        {
            throw new GitOperationException("not_changed", $"'{path}' is not in the index yet, so there is nothing to restore.");
        }

        // Git would delete a new folder or file that took the place of the old one.
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo));
        var parent = Path.GetDirectoryName(Path.GetFullPath(full));

        while (parent is not null && parent.Length > root.Length && !File.Exists(parent))
        {
            parent = Path.GetDirectoryName(parent);
        }

        if (Directory.Exists(full) || (parent is not null && parent.Length > root.Length))
        {
            throw new GitOperationException("in_the_way", $"Something else has the place of '{path}' now. Move or discard it first.");
        }

        return false;
    }

    private static IEnumerable<List<string>> Batches(List<string> paths)
    {
        var batch = new List<string>();
        var length = 0;

        foreach (var path in paths)
        {
            if (batch.Count > 0 && length + path.Length > MaxPathCharacters)
            {
                yield return batch;
                batch = [];
                length = 0;
            }

            batch.Add(path);
            length += path.Length + 3;
        }

        if (batch.Count > 0)
        {
            yield return batch;
        }
    }

    private async Task RecycleAsync(string repo, List<string> paths)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo));
        var files = paths.Select(p => Path.GetFullPath(Path.Combine(root, p))).ToList();
        var kept = await Recycle(files).ConfigureAwait(false);

        foreach (var file in files.Except(kept, StringComparer.Ordinal))
        {
            RemoveEmptyParents(root, file);
        }

        if (kept.Count > 0)
        {
            var names = kept.Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')).ToList();
            throw new GitOperationException(
                "recycle_failed",
                names.Count == 1
                    ? $"'{names[0]}' could not be moved to the Recycle Bin, so it was left in place."
                    : $"{names.Count} files could not be moved to the Recycle Bin, so they were left in place.",
                string.Join('\n', names));
        }
    }

    /// <summary>Git does not list empty folders, so a new folder would stay behind unseen.</summary>
    private static void RemoveEmptyParents(string root, string file)
    {
        try
        {
            for (var folder = Path.GetDirectoryName(file);
                folder is not null && folder.Length > root.Length && !Directory.EnumerateFileSystemEntries(folder).Any();
                folder = Path.GetDirectoryName(folder))
            {
                Directory.Delete(folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An empty folder is harmless.
        }
    }
}
