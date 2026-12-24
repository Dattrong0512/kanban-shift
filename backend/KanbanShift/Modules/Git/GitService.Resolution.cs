namespace KanbanShift.Modules.Git;

internal sealed partial class GitService
{
    // MERGE_HEAD is per-worktree and remains until Git completes or aborts the merge.
    internal static string? PendingMergeHead(string repo)
    {
        if (!WorkspaceGitCache.TryResolveGitDirs(repo, out var gitDir, out _))
        {
            return null;
        }

        try
        {
            return File.ReadAllText(Path.Combine(gitDir, "MERGE_HEAD")).Trim();
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    internal async Task StartResolutionAsync(string repo, string source, string? token, CancellationToken ct)
    {
        var preview = await PreviewMergeAsync(repo, source, ct: ct).ConfigureAwait(false);
        if (token is null || token != preview.PreviewToken || !preview.HasConflicts || preview.TargetDirty || PendingMergeHead(repo) is not null)
        {
            throw new GitOperationException("preview_stale", "Preview the conflicts again on a clean target checkout.");
        }

        try
        {
            var result = await GitRunner.RunAsync(repo, ["merge", "--no-commit", "--no-ff", preview.SourceSha!], GitRunner.HookTimeout, ct: ct).ConfigureAwait(false);
            if (PendingMergeHead(repo) != preview.SourceSha)
            {
                throw new GitOperationException("merge_failed", "Could not start the conflict resolution.", redactor.Redact(result.Message));
            }
        }
        finally
        {
            _cache.InvalidateRepository(repo);
        }
    }

    internal async Task FinishResolutionAsync(string repo, string? expectedHead, bool abort, CancellationToken ct)
    {
        if (expectedHead is null || expectedHead != PendingMergeHead(repo))
        {
            throw new GitOperationException("preview_stale", "The pending merge changed. Refresh the checkout.");
        }

        if (!abort)
        {
            await RequireResolvedIndexAsync(repo, ct).ConfigureAwait(false);
            await RequireMarkerFreeAsync(repo, [], ct).ConfigureAwait(false);
        }

        try
        {
            string[] args = abort ? ["merge", "--abort"] : ["commit", "--no-edit"];
            await GitRunner.RunCheckedAsync(repo, args, "resolution_failed", GitRunner.HookTimeout, ct: ct).ConfigureAwait(false);
        }
        finally
        {
            _cache.InvalidateRepository(repo);
        }
    }
}
