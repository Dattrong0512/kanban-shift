using System.Text.RegularExpressions;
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
        var locked = false;
        var prunable = false;

        void Flush()
        {
            if (path is not null)
            {
                result.Add(new WorktreeInfo(path, branch, head, result.Count == 0, locked, prunable));
            }

            path = null;
            head = null;
            branch = null;
            locked = false;
            prunable = false;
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
                locked = true;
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
        var baseTask = ResolveBaseAsync(repo, string.IsNullOrWhiteSpace(request.BaseBranch) ? branches.DefaultBase ?? "main" : request.BaseBranch.Trim(), ct);
        await Task.WhenAll(branchTask, baseTask).ConfigureAwait(false);

        var branch = await branchTask.ConfigureAwait(false);
        var (baseBranch, baseSha) = await baseTask.ConfigureAwait(false);
        var problems = new List<string>();
        var existing = branches.Local.FirstOrDefault(b => b.Name == branch);

        if (existing is null && baseSha is null)
        {
            problems.Add($"Base branch '{baseBranch}' does not exist. Refresh (fetch) or choose another base.");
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
                if (mainDirty)
                {
                    problems.Add("The main working tree has uncommitted changes. Commit them or use a worktree.");
                }

                if (checkedOutAt is not null && !SamePath(checkedOutAt, repo))
                {
                    problems.Add($"Branch '{branch}' is already checked out at {checkedOutAt}.");
                }

                commands.Add(existing is not null ? $"git switch {branch}" : $"git switch -c {branch} --no-track {baseBranch}");
            }
        }

        return new WorkspacePreview(branch, path, request.Mode, baseBranch, existing is not null, pathExists, checkedOutAt, canReuse,
            mainDirty, commands, problems, baseSha);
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

        if (preview.CanReuse)
        {
            if (!request.ReuseExisting)
            {
                throw new GitOperationException("exists", "This ticket already has a worktree. Choose “Reuse existing”.");
            }

            return new WorkspaceResult(preview.Branch, preview.Path, preview.Mode, Reused: true, preview.BaseBranch, preview.BaseSha);
        }

        if (preview.Problems.Count > 0)
        {
            throw new GitOperationException("preview_problems", preview.Problems[0], string.Join('\n', preview.Problems));
        }

        // The commit the preview found, not the name: a fetch in between may move the branch.
        var start = preview.BaseSha ?? preview.BaseBranch;

        if (preview.Mode == WorkspaceMode.Worktree)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(preview.Path)!);

            string[] args = preview.BranchExists
                ? [.. ParallelCheckout, "worktree", "add", preview.Path, preview.Branch]
                : [.. ParallelCheckout, "worktree", "add", "-b", preview.Branch, "--no-track", preview.Path, start];

            await GitRunner.RunCheckedAsync(repo, args, "worktree_failed", GitRunner.NetworkTimeout, ct: ct).ConfigureAwait(false);

            await RefreshIndexAsync(preview.Path).ConfigureAwait(false);
        }
        else
        {
            string[] args = preview.BranchExists
                ? [.. ParallelCheckout, "switch", preview.Branch]
                : [.. ParallelCheckout, "switch", "--create", preview.Branch, "--no-track", start];

            await GitRunner.RunCheckedAsync(repo, args, "switch_failed", ct: ct).ConfigureAwait(false);
        }

        cache?.InvalidateRepository(repo);
        return new WorkspaceResult(preview.Branch, preview.Path, preview.Mode, Reused: false, preview.BaseBranch, preview.BaseSha);
    }

    /// <summary>
    /// The new files are as new as the index, so Git would read all of them again on every status and diff.
    /// The worktree exists by now, so neither a failure nor a cancelled request may stop its creation here.
    /// </summary>
    private static async Task RefreshIndexAsync(string worktree)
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
        var target = worktrees.FirstOrDefault(w => SamePath(w.Path, worktreePath))
            ?? throw new GitOperationException("unknown_worktree", "That folder is not a worktree of this repository.");

        if (target.IsMain)
        {
            throw new GitOperationException("main_worktree", "The main working tree cannot be removed.");
        }

        if (Directory.Exists(target.Path))
        {
            var status = await git.GetStatusAsync(target.Path, ct).ConfigureAwait(false);

            if (!status.IsClean)
            {
                throw new GitOperationException("dirty", "The worktree has uncommitted changes. Commit or discard them first.");
            }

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

        watcher?.UnwatchPath(target.Path);
        await RemoveWorktreeDirectoryAsync(repo, target.Path, ct).ConfigureAwait(false);
        await GitRunner.RunAsync(repo, ["worktree", "prune"], ct: ct).ConfigureAwait(false);
        cache?.Invalidate(target.Path);
        cache?.InvalidateRepository(repo);
    }

    /// <summary>
    /// Post-merge cleanup (D26): safely removes a clean worktree whose commits are either merged into the main checkout
    /// or pushed to a remote, and optionally deletes its merged local branch with <c>git branch -d</c> (never <c>-D</c>).
    /// </summary>
    public async Task<CleanupResult> CleanupAsync(
        string repo,
        string? worktreePath,
        string? branchName,
        bool deleteBranch,
        CancellationToken ct = default)
    {
        var resolvedBranch = string.IsNullOrWhiteSpace(branchName) ? null : branchName.Trim();
        string? removedPath = null;
        var worktreeRemoved = false;
        string? deletedBranch = null;
        var branchDeleted = false;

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
                if (target.IsMain)
                {
                    throw new GitOperationException("main_worktree", "The main working tree cannot be removed.");
                }

                if (resolvedBranch is null && !string.IsNullOrWhiteSpace(target.Branch))
                {
                    resolvedBranch = target.Branch;
                }

                if (Directory.Exists(target.Path))
                {
                    var status = await git.GetStatusAsync(target.Path, ct).ConfigureAwait(false);

                    if (!status.IsClean)
                    {
                        throw new GitOperationException("dirty", "The worktree has uncommitted changes. Commit or discard them first.");
                    }

                    if (status.HasCommits)
                    {
                        var unpushed = await GitRunner
                            .RunAsync(target.Path, ["rev-list", "--count", "HEAD", "--not", "--remotes"], readOnly: true, ct: ct)
                            .ConfigureAwait(false);
                        var allPushed = unpushed.Ok
                            && int.TryParse(unpushed.Stdout.Trim(), out var unpushedCount)
                            && unpushedCount == 0;

                        var isMerged = false;

                        if (!allPushed)
                        {
                            var mainHead = await GitRunner
                                .RunAsync(repo, ["rev-parse", "--verify", "--quiet", "HEAD"], readOnly: true, ct: ct)
                                .ConfigureAwait(false);
                            var mainHeadSha = mainHead.Ok ? mainHead.Stdout.Trim() : string.Empty;

                            if (mainHeadSha.Length > 0)
                            {
                                var ancestor = await GitRunner
                                    .RunAsync(target.Path, ["merge-base", "--is-ancestor", "HEAD", mainHeadSha], readOnly: true, ct: ct)
                                    .ConfigureAwait(false);
                                isMerged = ancestor.Ok;
                            }
                        }

                        if (!allPushed && !isMerged)
                        {
                            throw new GitOperationException(
                                "unmerged_or_unpushed",
                                "This worktree has commits that are neither merged into the target branch nor pushed to a remote. Merge or push them first.");
                        }
                    }
                }

                watcher?.UnwatchPath(target.Path);
                await RemoveWorktreeDirectoryAsync(repo, target.Path, ct).ConfigureAwait(false);
                await GitRunner.RunAsync(repo, ["worktree", "prune"], ct: ct).ConfigureAwait(false);
                cache?.Invalidate(target.Path);
                cache?.InvalidateRepository(repo);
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

            await git.DeleteBranchAsync(repo, branch, ct).ConfigureAwait(false);
            deletedBranch = branch;
            branchDeleted = true;
        }

        return new CleanupResult(removedPath, deletedBranch, worktreeRemoved, branchDeleted);
    }

    private static async Task RemoveWorktreeDirectoryAsync(string repo, string worktreePath, CancellationToken ct)
    {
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

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^[A-Z][A-Z0-9_]{0,19}-[1-9][0-9]{0,8}$")]
    private static partial Regex IssueKeyPattern();
}
