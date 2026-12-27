using System.Text.RegularExpressions;
using KanbanShift.Infrastructure.MacOs;
using KanbanShift.Infrastructure.Text;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Modules.Git;

/// <summary>
/// Git side of the BeforeTicketStart hook (D29): one branch per ticket, either in its own worktree at
/// <c>&lt;root&gt;\&lt;projectShortId&gt;\&lt;TICKET-ID&gt;</c> or as a local branch in the main checkout.
/// Preview shows exactly what will run; nothing is created on preview or cancel. Removal is guarded (D26).
/// </summary>
internal sealed partial class WorktreeService(GitService git, WorkspaceGitCache? cache = null, RepoWatcher? watcher = null)
{
    /// <summary>Git writes files one by one unless told otherwise; four workers halve the time for a few thousand files.</summary>
    private static readonly string[] ParallelCheckout = ["-c", "checkout.workers=4"];

    public async Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repo, CancellationToken ct = default)
    {
        var output = await GitRunner
            .RunCheckedAsync(repo, ["worktree", "list", "--porcelain", "-z"], "worktree_failed", readOnly: true, ct: ct)
            .ConfigureAwait(false);

        var result = new List<WorktreeInfo>();
        string? path = null;
        string? head = null;
        string? branch = null;
        string? lockReason = null;
        var prunable = false;
        var bare = false;

        void Flush()
        {
            if (path is not null)
            {
                result.Add(new WorktreeInfo(path, branch, head, result.Count == 0, lockReason is not null, prunable, lockReason, bare));
            }

            path = null;
            head = null;
            branch = null;
            lockReason = null;
            prunable = false;
            bare = false;
        }

        foreach (var field in output.Split('\0'))
        {
            if (field.Length == 0)
            {
                Flush();
                continue;
            }

            if (field.StartsWith("worktree ", StringComparison.Ordinal))
            {
                path = Path.GetFullPath(field[9..]);
            }
            else if (field.StartsWith("HEAD ", StringComparison.Ordinal))
            {
                head = field[5..];
            }
            else if (field.StartsWith("branch refs/heads/", StringComparison.Ordinal))
            {
                branch = field[18..];
            }
            else if (field.StartsWith("locked", StringComparison.Ordinal))
            {
                lockReason = field[6..].Trim();
            }
            else if (field == "bare")
            {
                bare = true;
            }
            else if (field.StartsWith("prunable", StringComparison.Ordinal))
            {
                prunable = true;
            }
        }

        Flush();
        return result;
    }

    /// <summary>A ticket worktree next to the project: <c>&lt;parent&gt;\&lt;repo folder&gt;.worktrees\&lt;TICKET-ID&gt;</c>.</summary>
    internal static string BesideProject(string repo, string issueKey)
    {
        var full = Path.GetFullPath(repo).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(full) ?? full;
        var name = Path.GetFileName(full);
        return Path.GetFullPath(Path.Combine(parent, (name.Length > 0 ? name : "project") + ".worktrees", issueKey));
    }

    public async Task<WorkspacePreview> PreviewAsync(string repo, string worktreeRoot, string projectShortId, WorkspaceRequest request,
        CancellationToken ct = default)
    {
        var issueKey = request.IssueKey?.Trim() ?? "";

        if (!IssueKeyPattern().IsMatch(issueKey))
        {
            throw new GitOperationException("invalid_issue_key", "Ticket keys look like PROJ-102.");
        }

        // Independent questions run side by side: each Git process costs about 0.1 s.
        var branchesTask = git.GetBranchesAsync(repo, request.DefaultBaseBranch, ct);
        var worktreesTask = ListAsync(repo, ct);
        await Task.WhenAll(branchesTask, worktreesTask).ConfigureAwait(false);

        var branches = await branchesTask.ConfigureAwait(false);
        var worktrees = await worktreesTask.ConfigureAwait(false);
        string rawBranch;
        if (!string.IsNullOrWhiteSpace(request.BranchName))
        {
            rawBranch = request.BranchName.Trim();
        }
        else if (request.Mode == WorkspaceMode.LocalBranch && request.ReuseExisting && !string.IsNullOrWhiteSpace(branches.Current))
        {
            rawBranch = branches.Current;
        }
        else
        {
            rawBranch = BranchSlug.ForTicket(issueKey, request.Title);
        }

        var branchTask = GitRefs.ValidateBranchNameAsync(repo, rawBranch, ct);
        var explicitBase = string.IsNullOrWhiteSpace(request.BaseBranch) ? null : request.BaseBranch.Trim();
        var baseTask = ResolveBaseAsync(repo, explicitBase ?? branches.DefaultBase ?? "HEAD", ct);
        await Task.WhenAll(branchTask, baseTask).ConfigureAwait(false);

        var branch = await branchTask.ConfigureAwait(false);
        var (baseBranch, baseSha) = await baseTask.ConfigureAwait(false);
        var problems = new List<string>();
        var existing = branches.Local.FirstOrDefault(b => b.Name == branch);
        var unborn = baseSha is null && branches.DefaultBase is null
                     && worktrees.FirstOrDefault(w => w.IsMain) is { Branch: not null, HeadSha: { Length: > 0 } head }
                     && head.All(c => c == '0');

        if (!unborn && baseSha is null && (explicitBase is not null || existing is null))
        {
            problems.Add(explicitBase is null
                ? "No commit is available as a starting point. Make an initial commit or fetch a branch."
                : $"Base branch '{baseBranch}' does not exist. Refresh (fetch) or choose another base.");
        }

        // New worktrees live next to the project; a ticket started before that keeps its worktree under the app data folder.
        var legacyPath = Path.GetFullPath(Path.Combine(worktreeRoot, projectShortId, issueKey));
        var keepLegacy = worktrees.Any(w => SamePath(w.Path, legacyPath) && w.Branch == branch);
        var path = request.Mode == WorkspaceMode.Worktree
            ? keepLegacy ? legacyPath : BesideProject(repo, issueKey)
            : Path.GetFullPath(repo);

        var pathExists = request.Mode == WorkspaceMode.Worktree && Directory.Exists(path);
        var registered = worktrees.FirstOrDefault(w => SamePath(w.Path, path));
        var checkedOutAt = worktrees.FirstOrDefault(w => w.Branch == branch)?.Path;
        var canReuse = request.Mode == WorkspaceMode.Worktree && registered is not null && registered.Branch == branch;
        var mainDirty = false;
        var commands = new List<string>();

        if (request.Mode == WorkspaceMode.Worktree)
        {
            if (canReuse)
            {
                commands.Add($"(reuse existing worktree {path})");
            }
            else
            {
                if (pathExists)
                {
                    problems.Add($"The folder {path} already exists and is not this ticket's worktree.");
                }

                if (checkedOutAt is not null)
                {
                    problems.Add($"Branch '{branch}' is already checked out at {checkedOutAt}.");
                }

                commands.Add(existing is not null
                    ? $"git worktree add \"{path}\" {branch}"
                    : unborn
                        ? $"git worktree add --orphan -b {branch} \"{path}\""
                        : $"git worktree add -b {branch} --no-track \"{path}\" {baseBranch}");
            }
        }
        else
        {
            var status = await git.GetStatusAsync(repo, ct).ConfigureAwait(false);
            mainDirty = status.HasTrackedChanges;
            var onCurrentBranch = !status.Detached
                                  && !string.IsNullOrEmpty(status.Branch)
                                  && string.Equals(status.Branch, branch, StringComparison.Ordinal);

            if (onCurrentBranch && request.ReuseExisting)
            {
                canReuse = true;
                commands.Add($"(use current branch {branch} in {path})");
            }
            else
            {
                if (mainDirty && !unborn)
                {
                    problems.Add("The main working tree has uncommitted changes. Commit them or use a worktree.");
                }

                if (checkedOutAt is not null && !SamePath(checkedOutAt, repo))
                {
                    problems.Add($"Branch '{branch}' is already checked out at {checkedOutAt}.");
                }

                commands.Add(existing is not null ? $"git switch {branch}"
                    : unborn ? $"git switch -c {branch} --no-track" : $"git switch -c {branch} --no-track {baseBranch}");
            }
        }

        var trackedBase = baseSha is not null && baseBranch != "HEAD" && baseBranch != branch ? baseBranch : null;
        return new WorkspacePreview(branch, path, request.Mode, trackedBase, existing is not null, pathExists, checkedOutAt, canReuse,
            mainDirty, commands, problems, baseSha ?? existing?.Sha, unborn);
    }

    private static async Task<(string Branch, string? Sha)> ResolveBaseAsync(string repo, string baseBranch, CancellationToken ct)
    {
        if (baseBranch.StartsWith('-') || baseBranch.Length > 250)
        {
            throw new GitOperationException("invalid_ref", "Choose a valid base branch.");
        }

        var commit = await GitRunner
            .RunAsync(repo, ["rev-parse", "--verify", "--quiet", "--end-of-options", baseBranch + "^{commit}"], readOnly: true, ct: ct)
            .ConfigureAwait(false);
        var sha = commit.Stdout.Trim();
        return (baseBranch, commit.Ok && sha.Length > 0 ? sha : null);
    }

    public async Task<WorkspaceResult> CreateAsync(string repo, string worktreeRoot, string projectShortId, WorkspaceRequest request,
        CancellationToken ct = default)
    {
        var preview = await PreviewAsync(repo, worktreeRoot, projectShortId, request, ct).ConfigureAwait(false);

        if (preview.Problems.Count > 0)
        {
            throw new GitOperationException("preview_problems", preview.Problems[0], string.Join('\n', preview.Problems));
        }

        if (preview.CanReuse)
        {
            if (!request.ReuseExisting)
            {
                throw new GitOperationException("exists", "This ticket already has a worktree. Choose “Reuse existing”.");
            }

            return new WorkspaceResult(preview.Branch, preview.Path, preview.Mode, Reused: true, preview.BaseBranch, preview.BaseSha);
        }

        // The commit the preview found, not the name: a fetch in between may move the branch.
        var start = preview.BaseSha!;

        if (preview.Mode == WorkspaceMode.Worktree)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(preview.Path)!);

            string[] args = preview.BranchExists
                ? [.. ParallelCheckout, "worktree", "add", preview.Path, preview.Branch]
                : preview.Unborn
                    ? [.. ParallelCheckout, "worktree", "add", "--orphan", "-b", preview.Branch, preview.Path]
                    : [.. ParallelCheckout, "worktree", "add", "-b", preview.Branch, "--no-track", preview.Path, start];

            try
            {
                await GitRunner.RunCheckedAsync(repo, args, "worktree_failed", GitRunner.NetworkTimeout, ct: ct).ConfigureAwait(false);
            }
            catch (GitOperationException ex) when (preview.Unborn && ex.Message.Contains("unknown option", StringComparison.Ordinal)
                && ex.Message.Contains("orphan", StringComparison.Ordinal))
            {
                throw new GitOperationException("worktree_failed",
                    "A worktree before the first commit requires Git 2.42 or newer. Choose Local branch or update Git.", ex.Detail);
            }

            await RefreshIndexAsync(preview.Path).ConfigureAwait(false);
        }
        else
        {
            string[] args = preview.BranchExists
                ? [.. ParallelCheckout, "switch", preview.Branch]
                : preview.Unborn
                    ? [.. ParallelCheckout, "switch", "--create", preview.Branch, "--no-track"]
                    : [.. ParallelCheckout, "switch", "--create", preview.Branch, "--no-track", start];

            await git.RefreshIndexAsync(repo, await git.GetStatusAsync(repo, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            await GitRunner.RunCheckedAsync(repo, args, "switch_failed", ct: ct).ConfigureAwait(false);
        }

        cache?.InvalidateRepository(repo);
        return new WorkspaceResult(preview.Branch, preview.Path, preview.Mode, Reused: false, preview.BaseBranch, preview.BaseSha);
    }

    /// <summary>
    /// The new files are as new as the index, so Git would read all of them again on every status and diff.
    /// The worktree exists by now, so neither a failure nor a cancelled request may stop its creation here.
    /// </summary>
    internal static async Task RefreshIndexAsync(string worktree)
    {
        try
        {
            await GitRunner
                .RunAsync(worktree, ["update-index", "-q", "--refresh"], GitRunner.NetworkTimeout, ct: CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (GitOperationException)
        {
            // Git is only slower without it.
        }
    }

    /// <summary>Manual removal only (D26): blocked while the worktree has uncommitted changes or unpushed commits. Branch is kept.</summary>
    public async Task RemoveAsync(string repo, string worktreePath, CancellationToken ct = default)
    {
        var worktrees = await ListAsync(repo, ct).ConfigureAwait(false);
        var target = worktrees.FirstOrDefault(w => SamePath(w.Path, worktreePath) && !TeamGitNames.IsWorker(w))
            ?? throw new GitOperationException("unknown_worktree", "That folder is not a worktree of this repository.");

        var status = await RequireRemovableAsync(target, ct).ConfigureAwait(false);

        if (status is { HasCommits: true })
        {
            var unpushed = await GitRunner
                .RunAsync(target.Path, ["rev-list", "--count", "HEAD", "--not", "--remotes"], readOnly: true, ct: ct)
                .ConfigureAwait(false);

            if (!unpushed.Ok || !int.TryParse(unpushed.Stdout.Trim(), out var count))
            {
                var detail = string.IsNullOrWhiteSpace(unpushed.Stderr) ? unpushed.Stdout.Trim() : unpushed.Stderr.Trim();
                throw new GitOperationException(
                    "unpushed_check_failed",
                    "Could not verify whether this worktree has unpushed commits. Check the repository before removing it.",
                    string.IsNullOrWhiteSpace(detail) ? null : detail);
            }

            if (count > 0)
            {
                throw new GitOperationException("unpushed", $"The branch has {count} commit(s) that are not on any remote. Push them first.");
            }
        }

        await RemoveFolderAsync(repo, target, ct).ConfigureAwait(false);
    }

    /// <summary>Refuses the main checkout, a locked worktree, uncommitted files and commits that only a detached HEAD keeps.</summary>
    internal async Task<WorkingTreeStatus?> RequireRemovableAsync(WorktreeInfo target, CancellationToken ct = default)
    {
        if (target.IsMain)
        {
            throw new GitOperationException("main_worktree", "The main working tree cannot be removed.");
        }

        if (target.Locked)
        {
            throw new GitOperationException("locked", LockedText(target)!);
        }

        if (!Directory.Exists(target.Path))
        {
            return null;
        }

        var status = await git.GetStatusAsync(target.Path, ct).ConfigureAwait(false);

        if (!status.IsClean)
        {
            throw new GitOperationException("dirty", "The worktree has uncommitted changes. Commit or discard them first.");
        }

        if (status is { Detached: true, HeadSha: { } head } && await GitService.HasUnreachableCommitsAsync(target.Path, head, ct).ConfigureAwait(false))
        {
            throw new GitOperationException("unsaved_commits", UnsavedCommits);
        }

        return status;
    }

    internal const string UnsavedCommits = "Its commits are on no branch. Create a branch for them first.";

    internal static string? LockedText(WorktreeInfo worktree) => worktree switch
    {
        { Locked: false } => null,
        { LockReason: { Length: > 0 } reason } => "Git has locked this worktree: " + reason,
        _ => "Git has locked this worktree.",
    };

    /// <summary>Removes a worktree that passed <see cref="RequireRemovableAsync"/>. Never forced, and other worktrees are left alone.</summary>
    internal async Task RemoveFolderAsync(string repo, WorktreeInfo target, CancellationToken ct = default)
    {
        watcher?.UnwatchPath(target.Path);

        if (Directory.Exists(target.Path))
        {
            await git.RefreshIndexAsync(target.Path, await git.GetStatusAsync(target.Path, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        }

        try
        {
            await RemoveWorktreeDirectoryAsync(repo, target.Path, ct).ConfigureAwait(false);
        }
        finally
        {
            cache?.Invalidate(target.Path);
            cache?.InvalidateRepository(repo);
        }
    }

    /// <summary>The project's base branch and the worktree that has it checked out, or null for the folder when none has.</summary>
    internal async Task<(BranchList Branches, BaseBranch? Base, WorktreeInfo? Holder)> FindBaseAsync(string repo, string? preferredBase, CancellationToken ct = default)
    {
        var branchesTask = git.GetBranchesAsync(repo, preferredBase, ct);
        var worktreesTask = ListAsync(repo, ct);
        await Task.WhenAll(branchesTask, worktreesTask).ConfigureAwait(false);

        var branches = await branchesTask.ConfigureAwait(false);
        var worktrees = await worktreesTask.ConfigureAwait(false);
        var target = GitService.FindBase(branches);
        return (branches, target, target is null ? null : worktrees.FirstOrDefault(w => w.Branch == target.Name && Directory.Exists(w.Path)));
    }

    /// <summary>The folder a merge into the project's base runs in. Merging anywhere else would change an unrelated branch.</summary>
    internal async Task<CheckoutPlace> RequireBaseCheckoutAsync(string repo, string? preferredBase, CancellationToken ct = default)
    {
        var (_, target, holder) = await FindBaseAsync(repo, preferredBase, ct).ConfigureAwait(false);

        if (target is null)
        {
            throw new GitOperationException("no_base", "This project has no base branch.");
        }

        return holder is null
            ? throw new GitOperationException("base_not_open", $"No folder has {target.Name} checked out. Open it first.")
            : new CheckoutPlace(holder.Path, target.Name);
    }

    /// <summary>
    /// Post-merge cleanup (D26): safely removes a clean worktree whose commits are either merged into the project's base
    /// or pushed to a remote, and optionally deletes its merged local branch with <c>git branch -d</c> (never <c>-D</c>).
    /// </summary>
    public async Task<CleanupResult> CleanupAsync(
        string repo,
        string? worktreePath,
        string? branchName,
        bool deleteBranch,
        string? preferredBase = null,
        CancellationToken ct = default)
    {
        var resolvedBranch = string.IsNullOrWhiteSpace(branchName) ? null : branchName.Trim();
        string? removedPath = null;
        var worktreeRemoved = false;
        string? deletedBranch = null;
        var branchDeleted = false;
        var found = await FindBaseAsync(repo, preferredBase, ct).ConfigureAwait(false);

        if (deleteBranch && resolvedBranch is not null)
        {
            resolvedBranch = await GitRefs.ValidateBranchNameAsync(repo, resolvedBranch, ct).ConfigureAwait(false);
            var mainStatus = await git.GetStatusAsync(repo, ct).ConfigureAwait(false);

            if (!mainStatus.Detached && string.Equals(mainStatus.Branch, resolvedBranch, StringComparison.Ordinal))
            {
                throw new GitOperationException(
                    "branch_checked_out",
                    $"Branch '{resolvedBranch}' is currently checked out in the main repository and cannot be deleted.");
            }
        }

        if (!string.IsNullOrWhiteSpace(worktreePath))
        {
            var worktrees = await ListAsync(repo, ct).ConfigureAwait(false);
            var target = worktrees.FirstOrDefault(w => SamePath(w.Path, worktreePath));

            if (target is not null)
            {
                await RequireRemovableAsync(target, ct).ConfigureAwait(false);

                if (resolvedBranch is null && !string.IsNullOrWhiteSpace(target.Branch))
                {
                    resolvedBranch = target.Branch;
                }

                if (Directory.Exists(target.Path))
                {
                    var status = await git.GetStatusAsync(target.Path, ct).ConfigureAwait(false);

                    if (status.HasCommits)
                    {
                        var unpushed = await GitRunner
                            .RunAsync(target.Path, ["rev-list", "--count", "HEAD", "--not", "--remotes"], readOnly: true, ct: ct)
                            .ConfigureAwait(false);
                        var allPushed = unpushed.Ok
                            && int.TryParse(unpushed.Stdout.Trim(), out var unpushedCount)
                            && unpushedCount == 0;
                        var isMerged = !allPushed
                            && await GitService.IsMergedAsync(repo, found.Branches, target.Branch, [found.Base], null, ct).ConfigureAwait(false) == true;

                        if (!allPushed && !isMerged)
                        {
                            throw new GitOperationException(
                                "unmerged_or_unpushed",
                                "This worktree has commits that are neither merged into the target branch nor pushed to a remote. Merge or push them first.");
                        }
                    }
                }

                await RemoveFolderAsync(repo, target, ct).ConfigureAwait(false);
                removedPath = target.Path;
                worktreeRemoved = true;
            }
        }

        if (deleteBranch && !string.IsNullOrWhiteSpace(resolvedBranch))
        {
            var branch = await GitRefs.ValidateBranchNameAsync(repo, resolvedBranch, ct).ConfigureAwait(false);
            var mainStatus = await git.GetStatusAsync(repo, ct).ConfigureAwait(false);

            if (!mainStatus.Detached && string.Equals(mainStatus.Branch, branch, StringComparison.Ordinal))
            {
                throw new GitOperationException(
                    "branch_checked_out",
                    $"Branch '{branch}' is currently checked out in the main repository and cannot be deleted.");
            }

            var remainingWorktrees = await ListAsync(repo, ct).ConfigureAwait(false);

            if (remainingWorktrees.Any(w => string.Equals(w.Branch, branch, StringComparison.Ordinal)))
            {
                throw new GitOperationException(
                    "branch_checked_out",
                    $"Branch '{branch}' is checked out in another worktree and cannot be deleted.");
            }

            await git.DeleteBranchAsync(found.Holder?.Path ?? repo, branch, ct).ConfigureAwait(false);
            deletedBranch = branch;
            branchDeleted = true;
        }

        return new CleanupResult(removedPath, deletedBranch, worktreeRemoved, branchDeleted);
    }

    /// <summary>
    /// Windows refuses to rename a folder while a program uses anything in it. Asking first keeps a removal that cannot finish
    /// from deleting half of the files. Closing shells and watchers get a moment to let go.
    /// </summary>
    private static async Task RequireUnusedAsync(string worktreePath, CancellationToken ct)
    {
        if (OperatingSystem.IsMacOS())
        {
            // macOS would delete the folder under a running program.
            for (var attempt = 0; MacProcess.WorksIn(worktreePath); attempt++)
            {
                if (attempt >= 10)
                {
                    throw new GitOperationException("in_use", "A program is using this folder. Close it, then try again.");
                }

                await Task.Delay(200, ct).ConfigureAwait(false);
            }

            return;
        }

        var aside = worktreePath + ".ks-remove";

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(worktreePath, aside);
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 10)
                {
                    throw new GitOperationException("in_use", "A program is using this folder. Close it, then try again.", ex.Message);
                }

                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }

        // The folder must get its name back, so a cancelled request does not stop this.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(aside, worktreePath);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 50)
                {
                    throw new GitOperationException("in_use", $"A program is using this folder. It is now at '{aside}'.", ex.Message);
                }

                await Task.Delay(200, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static async Task RemoveWorktreeDirectoryAsync(string repo, string worktreePath, CancellationToken ct)
    {
        if (Directory.Exists(worktreePath))
        {
            await RequireUnusedAsync(worktreePath, ct).ConfigureAwait(false);
        }

        // Windows file watchers and exiting shells can hold a directory handle for a few hundred ms after close.
        // Git may unregister .git/worktrees/<name> before failing to rmdir the last locked folder, so a retry can
        // report "is not a working tree" even while the leftover directory still needs removal.
        var removedMetadata = false;

        for (var attempt = 0; ; attempt++)
        {
            if (!removedMetadata)
            {
                var res = await GitRunner.RunAsync(repo, ["worktree", "remove", worktreePath], ct: ct).ConfigureAwait(false);

                if (res.Ok)
                {
                    return;
                }

                var detail = (res.Stdout + "\n" + res.Stderr).Trim();

                if (attempt > 0 && detail.Contains("is not a working tree", StringComparison.OrdinalIgnoreCase))
                {
                    removedMetadata = true;
                }
                else
                {
                    var transientLock = detail.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
                        || detail.Contains("Unable to delete", StringComparison.OrdinalIgnoreCase)
                        || detail.Contains("failed to delete", StringComparison.OrdinalIgnoreCase)
                        || detail.Contains("being used by another process", StringComparison.OrdinalIgnoreCase);

                    if (!transientLock || attempt >= 10)
                    {
                        throw new GitOperationException("worktree_failed", res.Message, string.IsNullOrWhiteSpace(detail) ? null : detail);
                    }

                    await Task.Delay(200, ct).ConfigureAwait(false);
                    continue;
                }
            }

            if (!Directory.Exists(worktreePath))
            {
                return;
            }

            try
            {
                Directory.Delete(worktreePath, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 10)
                {
                    throw new GitOperationException("worktree_failed", $"Could not finish deleting worktree folder '{worktreePath}'.", ex.Message);
                }

                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }
    }

    internal static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^[A-Z][A-Z0-9_]{0,19}-[1-9][0-9]{0,8}$")]
    private static partial Regex IssueKeyPattern();
}
