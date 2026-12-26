using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;

namespace KanbanShift.Modules.Git;

internal sealed record LocalWorkspaceTarget(string Path, string? Branch, bool Clean);

internal sealed record LocalWorkspaceOptions(ActionState Checkout, ActionState Merge, ActionState Apply);

internal sealed record LocalWorkspacePreview(LocalWorkspaceTarget Target, string? TicketBranch, int Ahead, int Behind, bool HasUncommitted,
    string Token, LocalWorkspaceOptions Options, IReadOnlyList<string> Conflicts);

internal sealed record LocalWorkspaceResult(string Path, string? Branch);

internal sealed class LocalWorkspace(GitService git, CheckoutService checkouts, WorktreeService worktrees, ICheckoutTickets use)
{
    private sealed record Plan(LocalWorkspacePreview Preview, string MainHead, string TicketHead, string Tree, string? MergeBase);

    public async Task<LocalWorkspacePreview> PreviewAsync(ProjectDto project, string ticketId, CancellationToken ct)
    {
        var (main, worktree) = await FindAsync(project, ticketId, ct).ConfigureAwait(false);
        var plan = await BuildAsync(main, worktree, held: false, ct).ConfigureAwait(false);

        return plan.Preview;
    }

    public async Task<LocalWorkspaceResult> ApplyAsync(ProjectDto project, string ticketId, string? mode, string? token, CancellationToken ct)
    {
        if (mode is not ("checkout" or "merge" or "apply"))
        {
            throw new GitOperationException("invalid_mode", "Choose checkout, merge, or apply.");
        }

        var (main, worktree) = await FindAsync(project, ticketId, ct).ConfigureAwait(false);
        var busy = Unavailable(main, worktree, held: false);

        if (busy is not null)
        {
            throw new GitOperationException("local_unavailable", busy);
        }

        await using var lease = await use.HoldAsync(project.Id,
            [new(main.Path, CheckoutWork.ChangeFiles), new(worktree.Path, CheckoutWork.Commit)], ct).ConfigureAwait(false);
        var current = await checkouts.ListAsync(project, ct).ConfigureAwait(false);
        var heldMain = current.Find(item => item.Id == main.Id && item.Primary && !item.Missing) ?? throw Stale();
        var heldWorktree = current.Find(item => item.Id == worktree.Id && !item.Primary && !item.Missing && item.TicketId == ticketId)
            ?? throw Stale();
        var plan = await BuildAsync(heldMain, heldWorktree, held: true, ct).ConfigureAwait(false);

        if (!string.Equals(plan.Preview.Token, token, StringComparison.Ordinal))
        {
            throw Stale();
        }

        var state = mode switch
        {
            "checkout" => plan.Preview.Options.Checkout,
            "merge" => plan.Preview.Options.Merge,
            _ => plan.Preview.Options.Apply,
        };

        if (!state.Enabled)
        {
            throw new GitOperationException("local_unavailable", state.Reason ?? "This action is unavailable.");
        }

        try
        {
            if (mode == "checkout")
            {
                Checked(await GitRunner.RunAsync(main.Path, ["switch", "--no-overwrite-ignore", "--detach", plan.TicketHead],
                    writesFiles: true, ct: ct).ConfigureAwait(false), "checkout_failed");
            }
            else if (mode == "merge")
            {
                await CheckIgnoredMergePathsAsync(main.Path, plan.MainHead, plan.TicketHead, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                await git.MergeAsync(main.Path, heldWorktree.Branch!,
                    new GitService.MergeExpectation(heldMain.Branch!, plan.MainHead, plan.TicketHead), CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await ApplyTreeAsync(worktree.Path, main.Path, plan.MergeBase!, plan.Tree, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            git.Forget(main.Path);
        }

        var trees = await worktrees.ListAsync(project.RepoPath, CancellationToken.None).ConfigureAwait(false);
        var primary = trees.FirstOrDefault(item => item.Path == main.Path);

        return new LocalWorkspaceResult(main.Path, primary?.Branch);
    }

    internal static async Task ApplyChangesAsync(string worktree, string main, string mergeBase, CancellationToken ct)
    {
        var tree = await SnapshotTreeAsync(worktree, ct).ConfigureAwait(false);
        await ApplyTreeAsync(worktree, main, mergeBase, tree, ct).ConfigureAwait(false);
    }

    private async Task<(GitCheckout Main, GitCheckout Worktree)> FindAsync(ProjectDto project, string ticketId, CancellationToken ct)
    {
        var all = await checkouts.ListAsync(project, ct).ConfigureAwait(false);
        var main = all.Find(item => item.Primary && !item.Missing)
            ?? throw new GitOperationException("unknown_worktree", "The primary checkout is unavailable.");
        var worktree = all.Find(item => !item.Primary && !item.Missing && item.TicketId == ticketId)
            ?? throw new GitOperationException("unknown_worktree", "The ticket's worktree is unavailable.");

        return (main, worktree);
    }

    private async Task<Plan> BuildAsync(GitCheckout main, GitCheckout worktree, bool held, CancellationToken ct)
    {
        var mainHead = await GitRefs.ResolveCommitAsync(main.Path, "HEAD", ct).ConfigureAwait(false);
        var ticketHead = await GitRefs.ResolveCommitAsync(worktree.Path, "HEAD", ct).ConfigureAwait(false);
        var mergeBaseResult = await GitRunner.RunAsync(main.Path, ["merge-base", mainHead, ticketHead], readOnly: true, ct: ct)
            .ConfigureAwait(false);
        var mergeBase = mergeBaseResult.ExitCode == 1 ? null : Checked(mergeBaseResult, "preview_failed").Stdout.Trim();
        var difference = Checked(await GitRunner.RunAsync(main.Path, ["rev-list", "--left-right", "--count", $"{mainHead}...{ticketHead}"],
            readOnly: true, ct: ct).ConfigureAwait(false), "preview_failed");
        var counts = difference.Stdout.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var behind = int.Parse(counts[0], CultureInfo.InvariantCulture);
        var ahead = int.Parse(counts[1], CultureInfo.InvariantCulture);

        var clean = await IsCleanAsync(main.Path, ct).ConfigureAwait(false);
        var hasUncommitted = !await IsCleanAsync(worktree.Path, ct).ConfigureAwait(false);
        var tree = await SnapshotTreeAsync(worktree.Path, ct).ConfigureAwait(false);
        var identity = string.Join('\0', main.Id, worktree.Id, mainHead, ticketHead, tree);
        var token = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));

        var common = Unavailable(main, worktree, held) ?? (!clean ? "Commit or move the changes in the primary checkout first." : null);
        var committed = common
            ?? (hasUncommitted ? "Commit first, or choose Apply changes." : null)
            ?? (ahead == 0 ? "The ticket has no commits ahead of the primary checkout." : null)
            ?? (worktree.Branch is null ? "Check out the ticket branch first." : null);
        var merge = committed
            ?? (main.Branch is null ? "Check out a branch in the primary checkout first." : null)
            ?? (mergeBase is null ? "The checkouts have no common ancestor." : null);
        var apply = common ?? (mergeBase is null ? "The checkouts have no common ancestor." : null);
        IReadOnlyList<string> conflicts = [];

        if (merge is null)
        {
            var preview = await git.PreviewMergeAsync(main.Path, worktree.Branch!, main.Branch, ct).ConfigureAwait(false);
            conflicts = preview.ConflictingFiles;

            if (preview.HasConflicts || conflicts.Count != 0)
            {
                merge = "The merge has conflicts.";
            }
            else if (!preview.CanMerge)
            {
                merge = preview.Detail ?? "This branch cannot be merged.";
            }
        }

        var options = new LocalWorkspaceOptions(State(committed), State(merge), State(apply));
        var result = new LocalWorkspacePreview(new LocalWorkspaceTarget(main.Path, main.Branch, clean), worktree.Branch,
            ahead, behind, hasUncommitted, token, options, conflicts);

        return new Plan(result, mainHead, ticketHead, tree, mergeBase);
    }

    private static string? Unavailable(GitCheckout main, GitCheckout worktree, bool held) =>
        main.Locked ?? worktree.Locked ?? (held ? null : main.Busy ?? worktree.Busy);

    private static ActionState State(string? reason) => new(reason is null, reason);

    private static async Task<bool> IsCleanAsync(string folder, CancellationToken ct)
    {
        var status = Checked(await GitRunner.RunAsync(folder,
            ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=none"],
            readOnly: true, ct: ct).ConfigureAwait(false), "preview_failed");

        return status.Stdout.Length == 0;
    }

    private static async Task<string> SnapshotTreeAsync(string worktree, CancellationToken ct)
    {
        var scratch = Directory.CreateTempSubdirectory("ks-local-tree-");

        try
        {
            var environment = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = Path.Combine(scratch.FullName, "index") };
            await GitRunner.RunCheckedAsync(worktree, ["read-tree", "HEAD"], "snapshot_failed",
                environment: environment, ct: ct).ConfigureAwait(false);
            await GitRunner.RunCheckedAsync(worktree, ["add", "-A"], "snapshot_failed",
                environment: environment, ct: ct).ConfigureAwait(false);
            var tree = Checked(await GitRunner.RunAsync(worktree, ["write-tree"], environment: environment, ct: ct).ConfigureAwait(false),
                "snapshot_failed");

            return tree.Stdout.Trim();
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    private static async Task ApplyTreeAsync(string worktree, string main, string mergeBase, string tree, CancellationToken ct)
    {
        var scratch = Directory.CreateTempSubdirectory("ks-local-apply-");

        try
        {
            var patch = Path.Combine(scratch.FullName, "changes.patch");
            var names = Checked(await GitRunner.RunAsync(worktree,
                ["diff", "--no-ext-diff", "--no-renames", "--name-only", "-z", mergeBase, tree, "--"],
                readOnly: true, ct: ct).ConfigureAwait(false), "apply_failed");
            var paths = SplitPaths(names.Stdout);

            if (paths.Length == 0)
            {
                return;
            }

            await GitRunner.RunCheckedAsync(worktree,
                ["diff", "--no-ext-diff", "--no-textconv", "--no-color", "--no-relative", "--src-prefix=a/", "--dst-prefix=b/",
                    "--binary", "--full-index", $"--output={patch}", mergeBase, tree, "--"],
                "apply_failed", ct: ct).ConfigureAwait(false);

            var check = await GitRunner.RunAsync(main, ["apply", "--check", "--3way", "--", patch], readOnly: true, ct: ct)
                .ConfigureAwait(false);

            // A three-way check can succeed with unresolved hunks. Apply to a disposable index to detect them.
            var environment = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = Path.Combine(scratch.FullName, "index") };
            await GitRunner.RunCheckedAsync(main, ["read-tree", "HEAD"], "apply_failed", environment: environment, ct: ct)
                .ConfigureAwait(false);
            var trial = await GitRunner.RunAsync(main, ["apply", "--cached", "--3way", "--", patch], environment: environment, ct: ct)
                .ConfigureAwait(false);
            var unmerged = Checked(await GitRunner.RunAsync(main, ["ls-files", "--unmerged", "-z"], environment: environment,
                readOnly: true, ct: ct).ConfigureAwait(false), "apply_failed");
            var conflicts = SplitPaths(unmerged.Stdout)
                .Select(entry => entry[(entry.IndexOf('\t') + 1)..])
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            if (conflicts.Length != 0)
            {
                throw ApplyConflict(conflicts);
            }

            if (!check.Ok || !trial.Ok)
            {
                var failure = !check.Ok ? check : trial;
                var reported = paths.Where(path => failure.Stderr.Contains($": {path}:", StringComparison.Ordinal)
                    || failure.Stderr.Contains($"'{path}'", StringComparison.Ordinal)
                    || failure.Stderr.Contains($"\"{path}\"", StringComparison.Ordinal)).ToArray();
                throw ApplyConflict(reported.Length == 0 ? paths : reported, failure.Message);
            }

            var pathspecs = Path.Combine(scratch.FullName, "paths");
            await File.WriteAllTextAsync(pathspecs, names.Stdout, new UTF8Encoding(false), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            Checked(await GitRunner.RunAsync(main, ["apply", "--3way", "--", patch], writesFiles: true, ct: CancellationToken.None)
                .ConfigureAwait(false), "apply_failed");
            Checked(await GitRunner.RunAsync(main, ["reset", "-q", $"--pathspec-from-file={pathspecs}", "--pathspec-file-nul"],
                literalPathspecs: true, ct: CancellationToken.None).ConfigureAwait(false), "unstage_failed");
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    private static async Task CheckIgnoredMergePathsAsync(string main, string head, string source, CancellationToken ct)
    {
        var ignored = Checked(await GitRunner.RunAsync(main, ["ls-files", "-z", "--others", "--ignored", "--exclude-standard"],
            readOnly: true, ct: ct).ConfigureAwait(false), "merge_failed");

        if (ignored.Stdout.Length == 0)
        {
            return;
        }

        // Git merge may overwrite ignored files. Check the resulting tree before starting the merge.
        var merge = Checked(await GitRunner.RunAsync(main, ["merge-tree", "--write-tree", head, source], ct: ct)
            .ConfigureAwait(false), "merge_conflict");
        var tree = merge.Stdout.Split('\n', 2)[0].Trim();
        var diff = Checked(await GitRunner.RunAsync(main, ["diff", "--no-ext-diff", "--no-renames", "--name-only", "-z", head, tree, "--"],
            readOnly: true, ct: ct).ConfigureAwait(false), "merge_failed");
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var changed = SplitPaths(diff.Stdout);
        var blocked = SplitPaths(ignored.Stdout).FirstOrDefault(path => changed.Any(change =>
            path.Equals(change, comparison) || path.StartsWith(change + "/", comparison) || change.StartsWith(path + "/", comparison)));

        if (blocked is not null)
        {
            throw new GitOperationException("merge_conflict", $"The merge would overwrite the ignored workspace path '{blocked}'.");
        }
    }

    private static string[] SplitPaths(string value) => value.Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private static GitResult Checked(GitResult result, string code)
    {
        if (!result.Ok)
        {
            throw new GitOperationException(code, result.Message, result.Stderr);
        }

        return result;
    }

    private static GitOperationException ApplyConflict(IReadOnlyList<string> paths, string? detail = null)
    {
        var message = $"Changes could not be applied to {string.Join(", ", paths)}.";

        if (!string.IsNullOrWhiteSpace(detail))
        {
            message += $" {detail}";
        }

        return new GitOperationException("apply_conflict", message);
    }

    private static GitOperationException Stale() =>
        new("preview_stale", "The checkouts changed. Open Bring to Local again.");
}
