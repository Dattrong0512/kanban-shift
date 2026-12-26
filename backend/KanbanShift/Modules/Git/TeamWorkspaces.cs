using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using KanbanShift.Modules.Git.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Git;

/// <summary>D38: snapshot, workers' worktrees and clean-up. Merging is in the other part of this class.</summary>
internal sealed partial class TeamWorkspaces(FingerprintService fingerprints, WorktreeService worktrees, WorkspaceGitCache cache,
    ILogger<TeamWorkspaces> logger) : ITeamWorkspaces, IDisposable
{
    private static readonly TimeSpan RemovalTime = TimeSpan.FromSeconds(10);

    /// <summary>A second try of a worker must not wait long for its old folder: it can use another name.</summary>
    private static readonly TimeSpan ReplaceTime = TimeSpan.FromSeconds(3);

    /// <summary>The commits need an author, and the user may have none. They are never part of a branch.</summary>
    private static readonly Dictionary<string, string> Identity = new()
    {
        ["GIT_AUTHOR_NAME"] = "KanbanShift",
        ["GIT_AUTHOR_EMAIL"] = "kanbanshift@localhost",
        ["GIT_COMMITTER_NAME"] = "KanbanShift",
        ["GIT_COMMITTER_EMAIL"] = "kanbanshift@localhost",
    };

    /// <summary>Hooks of the user are for their own commits, not for hidden refs.</summary>
    private static readonly string[] NoHooks = ["-c", "core.hooksPath=/dev/null"];

    /// <summary>Runs that created something since the app started. A clean-up in the background may not know them yet.</summary>
    private readonly ConcurrentDictionary<string, bool> _started = new(StringComparer.Ordinal);

    /// <summary>Writing many worktrees at the same time is slower than a few after each other.</summary>
    private readonly SemaphoreSlim _checkouts = new(3, 3);

    public void Dispose() => _checkouts.Dispose();

    public Task<TeamSnapshot> SnapshotAsync(string workspacePath, string runId, CancellationToken ct = default) => WrapAsync(async () =>
    {
        Start(runId);
        var tree = await TreeAsync(workspacePath, ct).ConfigureAwait(false);
        var head = await GitRunner.RunAsync(workspacePath, ["rev-parse", "--verify", "--quiet", "HEAD^{commit}"], readOnly: true, ct: ct).ConfigureAwait(false);
        string[] parents = head.Ok ? [head.Stdout.Trim()] : [];
        var commit = await CommitAsync(workspacePath, tree, parents, $"KanbanShift snapshot {runId}", ct).ConfigureAwait(false);
        await SetRefAsync(workspacePath, TeamGitNames.RunRefs(runId) + "snapshot", commit, ct).ConfigureAwait(false);
        return new TeamSnapshot(commit, tree);
    });

    public Task<string> CreateWorkerAsync(string workspacePath, string runId, int position, string snapshotCommit, CancellationToken ct = default) =>
        WrapAsync(async () =>
        {
            Start(runId);
            var reason = LockReason(runId, position);
            var trees = await worktrees.ListAsync(workspacePath, ct).ConfigureAwait(false);
            var deadline = Environment.TickCount64 + (long)ReplaceTime.TotalMilliseconds;
            foreach (var old in trees.Where(t => t.LockReason == reason))
            {
                await RemoveWorktreeAsync(workspacePath, old, deadline).ConfigureAwait(false);
            }

            var folder = Path.Combine(ParentOf(workspacePath), TeamGitNames.WorkerFolder(runId, position));
            var path = folder;
            for (var letter = 'b'; Path.Exists(path) && letter <= 'z'; letter++)
            {
                path = folder + letter;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await _checkouts.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var added = await GitRunner.RunAsync(workspacePath, ["-c", "checkout.workers=4", "worktree", "add", "--detach", "--lock", "--reason", reason,
                    path, snapshotCommit], GitRunner.NetworkTimeout, ct: ct).ConfigureAwait(false);
                if (!added.Ok)
                {
                    throw new GitOperationException("worktree_failed", added.Message, added.Stderr);
                }

                // Without this the agent's first Git command reads every file again.
                await WorktreeService.RefreshIndexAsync(path).ConfigureAwait(false);
            }
            catch (GitOperationException)
            {
                await RemoveUnfinishedAsync(workspacePath, path).ConfigureAwait(false);
                throw;
            }
            finally
            {
                _checkouts.Release();
            }

            return path;
        });

    public Task<WorkerResult> CaptureAsync(string workerPath, string runId, int position, string snapshotCommit, CancellationToken ct = default) =>
        WrapAsync(async () =>
        {
            Start(runId);
            await RequireCompleteAsync(workerPath, LockReason(runId, position), ct).ConfigureAwait(false);
            string tree;
            try
            {
                tree = await TreeAsync(workerPath, ct).ConfigureAwait(false);
            }
            catch (GitOperationException ex) when (ex.Detail?.Contains("does not have a commit checked out", StringComparison.Ordinal) == true)
            {
                throw NestedRepository(ex.Detail);
            }

            var commit = await CommitAsync(workerPath, tree, [snapshotCommit], $"KanbanShift worker {runId}/{position}", ct).ConfigureAwait(false);
            var changes = await DiffAsync(workerPath, snapshotCommit, commit, ct).ConfigureAwait(false);
            if (changes.Find(c => c.NewMode == RepositoryMode && c.OldMode != RepositoryMode) is { } nested)
            {
                throw NestedRepository(nested.Path);
            }

            await SetRefAsync(workerPath, TeamGitNames.RunRefs(runId) + "worker-" + position, commit, ct).ConfigureAwait(false);
            return new WorkerResult(commit, [.. changes.Select(c => c.Path)]);
        });

    public Task RemoveAsync(string repoPath, string runId, bool keepResults, CancellationToken ct = default) => WrapAsync(async () =>
    {
        RequireRunId(runId);
        if (!Directory.Exists(repoPath))
        {
            return false;
        }

        var deadline = Environment.TickCount64 + (long)RemovalTime.TotalMilliseconds;
        foreach (var worktree in await worktrees.ListAsync(repoPath, ct).ConfigureAwait(false))
        {
            if (RunOf(worktree) == runId)
            {
                await RemoveWorktreeAsync(repoPath, worktree, deadline).ConfigureAwait(false);
            }
        }

        if (!keepResults)
        {
            await DeleteRefsAsync(repoPath, runId, ct).ConfigureAwait(false);
        }

        return true;
    });

    public Task CleanUpAsync(string repoPath, IReadOnlyCollection<string> keepRunIds, CancellationToken ct = default) => WrapAsync(async () =>
    {
        if (!Directory.Exists(repoPath))
        {
            LogMissingRepository(logger, repoPath);
            return false;
        }

        var deadline = Environment.TickCount64 + (long)RemovalTime.TotalMilliseconds;
        bool Keep(string runId) => keepRunIds.Contains(runId) || _started.ContainsKey(runId);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetDirectoryName(WorktreeService.BesideProject(repoPath, "x"))! };

        foreach (var worktree in await worktrees.ListAsync(repoPath, ct).ConfigureAwait(false))
        {
            folders.Add(Path.GetDirectoryName(worktree.Path) ?? worktree.Path);
            if (RunOf(worktree) is { } runId && !Keep(runId))
            {
                await RemoveWorktreeAsync(repoPath, worktree, deadline).ConfigureAwait(false);
            }
        }

        foreach (var runId in (await RefsAsync(repoPath, TeamGitNames.RefPrefix + "runs/", ct).ConfigureAwait(false))
            .Select(r => r.Name.Split('/')).Where(p => p.Length > 4).Select(p => p[3]).Distinct().Where(r => !Keep(r)).ToList())
        {
            await DeleteRefsAsync(repoPath, runId, ct).ConfigureAwait(false);
        }

        if (WorkspaceGitCache.TryResolveGitDirs(repoPath, out _, out var common))
        {
            foreach (var leftover in folders.Where(Directory.Exists).SelectMany(Directory.EnumerateDirectories).Where(f => IsLeftover(f, common)).ToList())
            {
                await FolderDeletion.TryDeleteAsync(leftover, deadline).ConfigureAwait(false);
            }
        }

        return true;
    });

    private static async Task<string> CommitAsync(string repo, string tree, IEnumerable<string> parents, string message, CancellationToken ct) =>
        (await GitRunner.RunCheckedAsync(repo, [.. NoHooks, "commit-tree", "--no-gpg-sign", tree, .. parents.SelectMany(p => new[] { "-p", p }), "-m", message],
            "merge_failed", environment: Identity, ct: ct).ConfigureAwait(false)).Trim();

    private static async Task SetRefAsync(string repo, string name, string commit, CancellationToken ct) =>
        await GitRunner.RunCheckedAsync(repo, [.. NoHooks, "update-ref", name, commit], "merge_failed", ct: ct).ConfigureAwait(false);

    private static async Task<List<(string Name, string Commit)>> RefsAsync(string repo, string prefix, CancellationToken ct)
    {
        var found = await GitRunner.RunCheckedAsync(repo, ["for-each-ref", "--format=%(objectname) %(refname)", prefix], "merge_failed", readOnly: true, ct: ct)
            .ConfigureAwait(false);
        return [.. found.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => l.Split(' ', 2)).Select(p => (p[1], p[0]))];
    }

    private async Task DeleteRefsAsync(string repo, string runId, CancellationToken ct)
    {
        foreach (var (name, _) in await RefsAsync(repo, TeamGitNames.RunRefs(runId), ct).ConfigureAwait(false))
        {
            var deleted = await GitRunner.RunAsync(repo, [.. NoHooks, "update-ref", "-d", name], ct: ct).ConfigureAwait(false);
            if (!deleted.Ok)
            {
                LogRefKept(logger, name, deleted.Message);
            }
        }
    }

    private static async Task<List<TestChangeService.Entry>> DiffAsync(string repo, string from, string to, CancellationToken ct, bool renames = false) =>
        TestChangeService.Parse(await GitRunner.RunCheckedAsync(repo,
            ["diff-tree", "-r", "-z", "--raw", "--no-abbrev", renames ? "-M" : "--no-renames", "--end-of-options", from, to],
            "diff_failed", GitRunner.NetworkTimeout, readOnly: true, ct: ct).ConfigureAwait(false));

    private async Task<string> TreeAsync(string folder, CancellationToken ct)
    {
        try
        {
            return (await fingerprints.ComputeAsync(folder, ct).ConfigureAwait(false)).Tree;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GitOperationException("git_timeout", "Git did not finish reading the files in time.");
        }
    }

    /// <summary>A folder whose creation stopped halfway gives a valid tree in which the missing files count as deleted.</summary>
    private async Task RequireCompleteAsync(string workerPath, string reason, CancellationToken ct)
    {
        var known = Directory.Exists(workerPath) && WorkspaceGitCache.TryResolveGitDirs(workerPath, out var gitDir, out var common)
            && gitDir != common && File.Exists(Path.Combine(gitDir, "index"))
            && (await worktrees.ListAsync(workerPath, ct).ConfigureAwait(false))
                .Any(t => t.LockReason == reason && WorktreeService.SamePath(t.Path, WorktreePath(gitDir) ?? workerPath));
        if (!known)
        {
            throw new GitOperationException("worker_incomplete", "The folder of this agent is not complete, so its files cannot be used.");
        }
    }

    /// <summary>The folder as Git wrote it down, which can differ from ours by a link in the path.</summary>
    private static string? WorktreePath(string gitDir)
    {
        var file = Path.Combine(gitDir, "gitdir");
        return File.Exists(file) ? Path.GetDirectoryName(Path.GetFullPath(Path.Combine(gitDir, File.ReadAllText(file).Trim()))) : null;
    }

    private async Task RemoveUnfinishedAsync(string repo, string path)
    {
        try
        {
            var deadline = Environment.TickCount64 + (long)ReplaceTime.TotalMilliseconds;
            var made = (await worktrees.ListAsync(repo, CancellationToken.None).ConfigureAwait(false))
                .FirstOrDefault(t => TeamGitNames.IsWorker(t) && Path.GetFileName(t.Path).Equals(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase));
            if (made is not null)
            {
                await RemoveWorktreeAsync(repo, made, deadline).ConfigureAwait(false);
            }
            else
            {
                await FolderDeletion.TryDeleteAsync(path, deadline).ConfigureAwait(false);
            }
        }
        catch (GitOperationException ex)
        {
            LogFolderKept(logger, path, ex.Message);
        }
    }

    /// <summary>
    /// Moves the folder away first. That fails while a program uses it, and then nothing has changed and the next clean-up tries again. Git only
    /// removes its own data afterwards, because some versions delete files behind a junction.
    /// </summary>
    private async Task RemoveWorktreeAsync(string repo, WorktreeInfo worktree, long deadline)
    {
        string? moved = null;
        while (moved is null && Directory.Exists(worktree.Path))
        {
            var target = $"{worktree.Path}{RemovedSuffix}{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(2))}";
            try
            {
                Directory.Move(worktree.Path, target);
                moved = target;
            }
            catch (DirectoryNotFoundException)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (Environment.TickCount64 >= deadline)
                {
                    LogFolderKept(logger, worktree.Path, ex.Message);
                    return;
                }

                await Task.Delay(200).ConfigureAwait(false);
            }
        }

        // Twice, because the worktree is locked.
        var removed = await GitRunner.RunAsync(repo, ["worktree", "remove", "--force", "--force", worktree.Path], ct: CancellationToken.None).ConfigureAwait(false);
        if (!removed.Ok)
        {
            LogFolderKept(logger, worktree.Path, removed.Message);
        }

        cache.Invalidate(repo);
        if (moved is not null && !await FolderDeletion.TryDeleteAsync(moved, deadline).ConfigureAwait(false))
        {
            LogFolderKept(logger, moved, "in use");
        }
    }

    /// <summary>Next to the ticket's worktree, or in the folder for worktrees when the ticket uses the project folder itself.</summary>
    private static string ParentOf(string workspacePath) =>
        WorkspaceGitCache.TryResolveGitDirs(workspacePath, out var gitDir, out var common) && gitDir != common
            ? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspacePath)))!
            : Path.GetDirectoryName(WorktreeService.BesideProject(workspacePath, "x"))!;

    private static bool IsLeftover(string folder, string commonDir)
    {
        if (!LeftoverPattern().IsMatch(Path.GetFileName(folder)))
        {
            return false;
        }

        var file = Path.Combine(folder, ".git");
        if (!File.Exists(file))
        {
            return !Directory.EnumerateFileSystemEntries(folder).Any();
        }

        var line = File.ReadLines(file).FirstOrDefault() ?? "";
        return line.StartsWith("gitdir:", StringComparison.Ordinal)
            && Path.GetFullPath(line["gitdir:".Length..].Trim()).StartsWith(Path.TrimEndingDirectorySeparator(commonDir) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }

    private void Start(string runId)
    {
        RequireRunId(runId);
        _started.TryAdd(runId, true);
    }

    private static void RequireRunId(string runId)
    {
        if (!RunIdPattern().IsMatch(runId))
        {
            throw new ArgumentException("A run id has 6 to 40 letters and digits.", nameof(runId));
        }
    }

    private static string LockReason(string runId, int position) => $"{TeamGitNames.LockReasonPrefix}{runId}/{position}";

    private static string? RunOf(WorktreeInfo worktree) =>
        TeamGitNames.IsWorker(worktree) ? worktree.LockReason![TeamGitNames.LockReasonPrefix.Length..].Split('/')[0] : null;

    private static GitOperationException NestedRepository(string detail) =>
        new("nested_repository", "The agent created a Git repository inside its folder, so its files cannot be stored.", detail);

    private static async Task<T> WrapAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (GitOperationException ex)
        {
            throw new WorkspaceException(ex.Code, ex.Message, ex.Detail);
        }
    }

    private const string RepositoryMode = "160000";
    private const string RemovedSuffix = ".ks-remove-";

    [GeneratedRegex("^[0-9A-Za-z]{6,40}$")]
    private static partial Regex RunIdPattern();

    [GeneratedRegex(@"^[0-9a-z]{6}-w\d+[a-z]?\.ks-remove-[0-9a-f]{4}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LeftoverPattern();

    [LoggerMessage(Level = LogLevel.Information, Message = "The folder {Path} of an agent team stays for now: {Reason}")]
    private static partial void LogFolderKept(ILogger logger, string path, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The ref {Name} of an agent team stays for now: {Reason}")]
    private static partial void LogRefKept(ILogger logger, string name, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "No clean-up of agent teams in {Path}: the folder does not exist")]
    private static partial void LogMissingRepository(ILogger logger, string path);
}
