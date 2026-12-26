using System.Security.Cryptography;
using System.Text;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;

namespace KanbanShift.Modules.Git;

internal sealed record CheckoutRequest(string? Message, string? Scope, bool Push, string? PreviewToken, bool AcknowledgeSecrets,
    string? RemoteBranch, string? Token, bool AllowMergeCommit, bool DeleteMergedBranch, string[]? Paths,
    string? Branch = null, string? AmendHead = null, string? StashSha = null, bool IncludeStaged = false,
    string? Expected = null, string? Content = null, string? Remote = null);

internal sealed partial class CheckoutService(GitService git, WorktreeService worktrees, GitDiffService diff, ICheckoutTickets tickets)
{
    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public async Task<List<GitCheckout>> ListAsync(ProjectDto p, CancellationToken ct)
    {
        var trees = (await worktrees.ListAsync(p.RepoPath, ct).ConfigureAwait(false)).Where(t => !t.Bare && !TeamGitNames.IsWorker(t)).ToArray();
        var branches = await git.GetBranchesAsync(p.RepoPath, p.DefaultBaseBranch, ct).ConfigureAwait(false);
        var target = GitService.FindBase(branches);
        var use = await tickets.DescribeAsync(p.Id, trees.Select(t => new CheckoutPlace(t.Path, t.Branch)).ToList(), ct).ConfigureAwait(false);
        return trees.Select((t, i) => new GitCheckout(Digest($"{p.Id}:{t.Path}:{t.Branch}"), Path.GetFileName(t.Path), t.Path,
            string.Equals(Path.TrimEndingDirectorySeparator(p.RepoPath), t.Path, StringComparison.OrdinalIgnoreCase), t.Branch, t.HeadSha,
            target is not null && target.Name == t.Branch, use[i].TicketId, use[i].TicketKey, WorktreeService.LockedText(t), use[i].Busy,
            !Directory.Exists(t.Path))).ToList();
    }

    internal async Task<MergeResult> MergePrimaryAsync(ProjectDto project, MergeRequest request, CancellationToken ct)
    {
        var primary = (await ListAsync(project, ct).ConfigureAwait(false)).Find(t => t.Primary && !t.Missing)
            ?? throw new GitOperationException("unknown_worktree", "The primary checkout is unavailable.");
        await using var lease = await tickets.HoldAsync(project.Id, [new(primary.Path, CheckoutWork.ChangeFiles)], ct).ConfigureAwait(false);
        return await git.MergeReviewedAsync(primary.Path, request.SourceBranch ?? "", request.PreviewToken, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<GitCheckout> FindAsync(ProjectDto p, string id, CancellationToken ct) =>
        (await ListAsync(p, ct).ConfigureAwait(false)).FirstOrDefault(t => t.Id == id && !t.Missing)
        ?? throw new GitOperationException("unknown_worktree", "This checkout changed or disappeared. Refresh the list.");

    /// <summary>The checkout's folder and the full path of a file in it.</summary>
    internal async Task<(string Folder, string File)> LocateAsync(ProjectDto p, string id, string? path, CancellationToken ct)
    {
        var folder = (await FindAsync(p, id, ct).ConfigureAwait(false)).Path;
        var file = Path.GetFullPath(Path.Combine(folder, GitRefs.NormalizeRelativePath(folder, path)));
        return File.Exists(file) ? (folder, file) : throw new GitOperationException("missing_file", "This file is not on disk any more.");
    }

    internal async Task<string> FolderAsync(ProjectDto p, string id, CancellationToken ct) => (await FindAsync(p, id, ct).ConfigureAwait(false)).Path;

    /// <summary>Runs <paramref name="action"/> while no agent writes in the folder.</summary>
    internal async Task<T> EditFilesAsync<T>(ProjectDto p, string id, Func<string, Task<T>> action, CancellationToken ct)
    {
        var checkout = await FindAsync(p, id, ct).ConfigureAwait(false);
        if (checkout.Locked is { } locked)
        {
            throw new GitOperationException("locked", locked);
        }

        await using (await tickets.HoldAsync(p.Id, [new(checkout.Path, CheckoutWork.EditFiles)], ct).ConfigureAwait(false))
        {
            return await action(checkout.Path).ConfigureAwait(false);
        }
    }

    private async Task<TrackPreview> TrackPreviewAsync(GitCheckout t, string? remoteBranch, CancellationToken ct)
    {
        var known = (await git.GetBranchesAsync(t.Path, ct).ConfigureAwait(false)).Remote.FirstOrDefault(r => r.Name == remoteBranch)
            ?? throw new GitOperationException("unknown_ref", $"Remote branch '{remoteBranch}' was not found. Fetch and try again.");
        await git.FetchAsync(t.Path, known.Remote, ct).ConfigureAwait(false);
        var branches = await git.GetBranchesAsync(t.Path, ct).ConfigureAwait(false);
        var fresh = branches.Remote.FirstOrDefault(r => r.Name == remoteBranch)
            ?? throw new GitOperationException("unknown_ref", $"'{remoteBranch}' no longer exists on the remote.");
        var branch = GitService.FindLocal(branches, t.Branch) ?? throw new GitOperationException("detached", "Check out a branch first.");
        var (ahead, behind) = await GitService.CompareTipsAsync(t.Path, branch.Sha, fresh.Sha, ct).ConfigureAwait(false);
        return new TrackPreview(fresh.Name, branch.Upstream, ahead, behind, Digest($"{t.Id}:{branch.Sha}:{branch.Upstream}:{fresh.Name}:{fresh.Sha}"));
    }

    private async Task<CheckoutState> StateAsync(ProjectDto p, GitCheckout t, CancellationToken ct)
    {
        var status = await git.GetStatusAsync(t.Path, ct).ConfigureAwait(false);
        var branches = await git.GetBranchesAsync(t.Path, p.DefaultBaseBranch, ct).ConfigureAwait(false);
        var target = GitService.FindBase(branches);
        var branch = GitService.FindLocal(branches, status.Branch);
        var merged = await GitService.IsMergedAsync(t.Path, branches, status.Branch, [target], null, ct).ConfigureAwait(false) == true;
        var remote = await git.DefaultRemoteAsync(t.Path, ct).ConfigureAwait(false);
        var upstream = branch?.Upstream is { } name ? new CheckoutUpstream(name, branch.UpstreamGone) : null;
        var unavailable = t.Busy ?? t.Locked;
        var detached = unavailable ?? (status.Detached ? "Check out a branch first." : null);
        var dirty = detached ?? (!status.IsClean ? "Commit local changes first." : null);
        var noRemote = remote is null ? "No remote is configured." : null;
        var tracking = dirty ?? (upstream is not { Gone: false } ? "Track an existing remote branch first." : null);
        var noBase = dirty ?? (target is null || target.Name == t.Branch ? "Choose a feature branch first." : null);
        var (baseAhead, baseBehind) = status.HeadSha is { } head && target is not null && target.Name != t.Branch
            ? await GitService.CompareTipsAsync(t.Path, head, target.Remote?.Sha ?? target.Local!.Sha, ct).ConfigureAwait(false)
            : (0, 0);
        var follows = detached ?? (branch?.Upstream is null ? "This branch follows no remote branch." : null);
        static ActionState Action(string? why) => new(why is null, why);
        var actions = new Dictionary<string, ActionState>
        {
            ["openMain"] = Action(t.HoldsBase ? "Already on the base branch." : null),
            ["track"] = Action(detached ?? noRemote),
            ["track-preview"] = Action(detached ?? noRemote),
            ["change-upstream"] = Action(follows),
            ["stop-tracking"] = Action(follows),
            ["fetch"] = Action(unavailable ?? noRemote),
            ["pull"] = Action(tracking),
            ["sync"] = Action(tracking),
            ["push"] = Action(detached ?? noRemote),
            ["commit"] = Action(detached ?? (status.IsClean ? "No changes to commit." : null)),
            ["merge"] = Action(detached),
            ["updateFromBase"] = Action(noBase),
            ["removeWorktree"] = Action(unavailable ?? (t.Primary || t.HoldsBase ? "Keep the primary and base checkouts." :
                !status.IsClean ? "Commit local changes first." : null)),
        };
        return new CheckoutState(t, status, upstream, remote is null ? null : $"{remote}/{status.Branch}", target?.Name, merged, actions)
        {
            PendingMergeHead = GitService.PendingMergeHead(t.Path),
            BaseAhead = baseAhead,
            BaseBehind = baseBehind,
            RemoteBranch = branches.Remote.FirstOrDefault(r => r.ShortName == status.Branch && r.Remote == remote)?.Name
                ?? branches.Remote.FirstOrDefault(r => r.ShortName == status.Branch)?.Name,
            Remotes = await git.RemotesAsync(t.Path, ct).ConfigureAwait(false),
        };
    }

    public async Task<CheckoutState> MainAsync(ProjectDto p, CancellationToken ct)
    {
        var list = await ListAsync(p, ct).ConfigureAwait(false);
        if (list.Find(t => t.HoldsBase && !t.Missing) is { } opened)
        {
            return await StateAsync(p, opened, ct).ConfigureAwait(false);
        }

        var primary = list.Find(t => t.Primary) ?? throw new GitOperationException("unknown_worktree", "No primary folder.");
        var target = (await worktrees.FindBaseAsync(p.RepoPath, p.DefaultBaseBranch, ct).ConfigureAwait(false)).Base
            ?? throw new GitOperationException("no_base", "Configure a base branch first.");
        await using (await tickets.HoldAsync(p.Id, [new(primary.Path, CheckoutWork.ChangeFiles)], ct).ConfigureAwait(false))
        {
            ct = CancellationToken.None;
            if (!(await git.GetStatusAsync(primary.Path, ct).ConfigureAwait(false)).IsClean)
            {
                throw new GitOperationException("dirty", "Commit local changes in the main folder first.");
            }

            await git.SwitchAsync(primary.Path, target.Name, target.Local is null ? target.Remote?.Name : null, ct).ConfigureAwait(false);
        }

        return await StateAsync(p, (await ListAsync(p, ct).ConfigureAwait(false)).First(t => t.Primary), ct).ConfigureAwait(false);
    }

    private async Task<(SyncPreview Preview, string Sha)> SyncPreviewAsync(GitCheckout t, CancellationToken ct)
    {
        var (branch, sha) = await git.FetchUpstreamAsync(t.Path, t.Branch!, ct).ConfigureAwait(false);
        var token = Digest($"{t.Id}:{branch.Sha}:{branch.Upstream}:{sha}");
        return (new SyncPreview(branch.Upstream!, branch.Behind, branch.Ahead, branch.Behind > 0 && branch.Ahead > 0, token), sha);
    }

    private async Task<(QuickMergePreview Preview, CheckoutPlace Target, string? Sha)> PreviewAsync(ProjectDto p, GitCheckout t, CancellationToken ct)
    {
        var use = (await tickets.DescribeAsync(p.Id, [new(t.Path, t.Branch)], ct).ConfigureAwait(false))[0];
        var target = await worktrees.RequireBaseCheckoutAsync(p.RepoPath, use.BaseBranch ?? p.DefaultBaseBranch, ct).ConfigureAwait(false);
        var status = await git.GetStatusAsync(target.Path, ct).ConfigureAwait(false);
        var preview = await git.PreviewMergeAsync(target.Path, t.Branch!, target.Branch, ct).ConfigureAwait(false);
        var verified = use.VerifiedTree is not null && t.HeadSha is not null &&
            use.VerifiedTree == await GitService.TreeOfAsync(t.Path, t.HeadSha, ct).ConfigureAwait(false);
        var token = Digest($"{t.Id}:{t.HeadSha}:{target.Path}:{target.Branch}:{status.HeadSha}");
        return (new QuickMergePreview(preview, verified && status.IsClean && preview.BehindCommits == 0, token), target, status.HeadSha);
    }

    public async Task<object> ReadAsync(ProjectDto p, string id, string? action, DiffMode mode, CancellationToken ct)
    {
        var t = await FindAsync(p, id, ct).ConfigureAwait(false);
        return action switch
        {
            null or "" => await StateAsync(p, t, ct).ConfigureAwait(false),
            "branches" => await git.GetBranchesAsync(t.Path, p.DefaultBaseBranch, ct).ConfigureAwait(false),
            "stashes" => await GitService.StashesAsync(t.Path, ct).ConfigureAwait(false),
            "lock" => IndexLock.Read(t.Path, DateTime.UtcNow),
            "changes" => await diff.GetChangesAsync(t.Path, mode, p.DefaultBaseBranch, ct: ct).ConfigureAwait(false),
            "push/preview" => await git.PreviewPublishAsync(t.Path, null, ct).ConfigureAwait(false),
            "sync/preview" => (await SyncPreviewAsync(t, ct).ConfigureAwait(false)).Preview,
            "merge/preview" => (await PreviewAsync(p, t, ct).ConfigureAwait(false)).Preview,
            _ => throw new GitOperationException("invalid_action", "Unknown Git operation."),
        };
    }

    private static void CheckToken(string? token, string current)
    {
        if (token != current)
        {
            throw new GitOperationException("preview_stale", "The branches moved. Refresh the preview and try again.");
        }
    }

    public async Task<object> WriteAsync(ProjectDto p, string id, string action, CheckoutRequest body, CancellationToken ct)
    {
        var t = await FindAsync(p, id, ct).ConfigureAwait(false);
        if (action == "compare")
        {
            return await CompareAsync(p, t, body, ct).ConfigureAwait(false);
        }

        if (action == "publish-preview")
        {
            return await git.PreviewPublishAsync(t.Path, body.Remote, ct).ConfigureAwait(false);
        }

        if (action == "merge-policy")
        {
            await GitRunner.RunCheckedAsync(t.Path, ["config", "--local", "kanbanshift.allowLocalMerge",
                body.Scope switch
                {
                    "allow" => "true",
                    "block" => "false",
                    _ => throw new GitOperationException("invalid_policy", "Choose allow or block."),
                }], "config_failed", ct: ct).ConfigureAwait(false);
            return new { enabled = await GitService.LocalMergeEnabledAsync(t.Path, ct).ConfigureAwait(false) };
        }

        var state = await StateAsync(p, t, ct).ConfigureAwait(false);
        var key = action switch
        {
            "remove" => "removeWorktree",
            "update-from-base" => "updateFromBase",
            _ => action,
        };
        if (state.Actions.TryGetValue(key, out var check) && !check.Enabled)
        {
            throw new GitOperationException("unavailable", check.Reason!);
        }

        // DescribeAsync sees our own workspace lease as busy after HoldAsync.
        if (key is "prepare-conflicts" or "merge-current" or "resolve-local" or "abort-resolution" or "continue-resolution" or "pr-preview" or "create-pr" && t.Busy is not null)
        {
            throw new GitOperationException("busy", t.Busy);
        }

        var folders = new List<CheckoutHold> { new(t.Path, key switch
        {
            "removeWorktree" => CheckoutWork.Remove,
            "prepare-conflicts" or "merge-current" or "resolve-local" or "abort-resolution" or "continue-resolution" or "merge" or "pull" or "sync" or "updateFromBase" or "switch" or "create" or "stash" or "apply-stash" => CheckoutWork.ChangeFiles,
            "discard" or "save-file" => CheckoutWork.EditFiles,
            _ => CheckoutWork.Commit,
        }) };
        if (key == "merge")
        {
            folders.Add(new((await PreviewAsync(p, t, ct).ConfigureAwait(false)).Target.Path, CheckoutWork.ChangeFiles));
        }

        string? sha = null;
        string? pushError = null;
        await using (await tickets.HoldAsync(p.Id, folders, ct).ConfigureAwait(false))
        {
            // The user started this action, so it finishes even when the browser goes away.
            ct = CancellationToken.None;
            t = await FindAsync(p, id, ct).ConfigureAwait(false);
            var path = t.Path;
            if (key is not ("stash" or "create" or "discard" or "save-file" or "continue-resolution" or "abort-resolution") && folders[0].Work != CheckoutWork.Commit && !(await git.GetStatusAsync(path, ct).ConfigureAwait(false)).IsClean)
            {
                throw new GitOperationException("dirty", "Commit local changes first.");
            }

            switch (key)
            {
                case "pr-preview":
                case "create-pr":
                    return await PullRequestAsync(p, t, body, key == "create-pr", ct).ConfigureAwait(false);
                case "prepare-conflicts":
                    var plan = await CompareAsync(p, t, body, ct).ConfigureAwait(false);
                    CheckToken(body.Token, plan.Token);
                    if (!plan.Remote || !plan.Preview.HasConflicts || t.TicketId is null || t.TicketId != body.Expected ||
                        t.HoldsBase || t.Locked is not null || state.Base == t.Branch)
                    {
                        throw new GitOperationException("resolve_blocked", "Compare the tracked base from an idle ticket first.");
                    }

                    await git.PrepareConflictsAsync(path, plan.SourceSha, ct).ConfigureAwait(false);
                    return new { prepared = true };
                case "merge-current":
                    if (t.Locked is not null)
                    {
                        throw new GitOperationException("locked", "This checkout is locked.");
                    }

                    var comparison = await CompareAsync(p, t, body, ct).ConfigureAwait(false);
                    CheckToken(body.Token, comparison.Token);
                    if (comparison.Remote || !comparison.Preview.CanMerge || comparison.Preview.AlreadyUpToDate)
                    {
                        throw new GitOperationException("merge_blocked", "Review the local branches again.");
                    }

                    await git.MergeAsync(path, comparison.Preview.SourceBranch,
                        new GitService.MergeExpectation(t.Branch!, t.HeadSha, comparison.SourceSha), ct).ConfigureAwait(false);
                    break;
                case "switch":
                case "create":
                    if (t.Locked is not null)
                    {
                        throw new GitOperationException("locked", t.Locked);
                    }

                    if (action == "create")
                    {
                        await git.CreateBranchAsync(path, body.Branch, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await git.SwitchAsync(path, body.Branch ?? "", body.RemoteBranch, ct).ConfigureAwait(false);
                    }

                    break;
                case "stash":
                case "apply-stash":
                    if (t.Locked is not null)
                    {
                        throw new GitOperationException("locked", t.Locked);
                    }

                    await git.ChangeStashAsync(path, action == "stash" ? null : body.StashSha ?? "", body.Message, ct).ConfigureAwait(false);
                    break;
                case "fetch":
                    await git.FetchAsync(path, ct: ct).ConfigureAwait(false);
                    break;
                case "track-preview":
                    return await TrackPreviewAsync(t, body.RemoteBranch, ct).ConfigureAwait(false);
                case "change-upstream":
                    CheckToken(body.Token, (await TrackPreviewAsync(t, body.RemoteBranch, ct).ConfigureAwait(false)).Token);
                    await git.TrackAsync(path, t.Branch!, body.RemoteBranch!, ct).ConfigureAwait(false);
                    break;
                case "stop-tracking":
                    await git.StopTrackingAsync(path, t.Branch!, ct).ConfigureAwait(false);
                    break;
                case "track":
                    await git.TrackAsync(path, t.Branch!, body.RemoteBranch ?? "", ct).ConfigureAwait(false);
                    break;
                case "stage":
                    await git.StageAsync(path, body.Paths ?? [], ct).ConfigureAwait(false);
                    break;
                case "unstage":
                    await git.UnstageAsync(path, body.Paths ?? [], ct).ConfigureAwait(false);
                    break;
                case "discard":
                    if (t.Locked is not null)
                    {
                        throw new GitOperationException("locked", t.Locked);
                    }

                    await git.DiscardAsync(path, body.Paths ?? [], body.IncludeStaged, ct).ConfigureAwait(false);
                    break;
                case "save-file":
                    if (t.Locked is not null)
                    {
                        throw new GitOperationException("locked", t.Locked);
                    }

                    await git.SaveFileAsync(path, body.Paths is [var file] ? file : null, body.Expected, body.Content, ct).ConfigureAwait(false);
                    break;
                case "remove-lock":
                    IndexLock.Remove(path, DateTime.UtcNow);
                    break;
                case "push":
                    CheckToken(body.PreviewToken, (await git.PreviewPublishAsync(path, body.Remote, ct).ConfigureAwait(false)).PreviewToken);
                    await git.PushAsync(path, body.Remote, body.AcknowledgeSecrets, body.PreviewToken, ct).ConfigureAwait(false);
                    break;
                case "commit":
                    if (body.AmendHead is not null && (body.Push || t.HeadSha != body.AmendHead))
                    {
                        throw new GitOperationException("preview_stale", "Amend only the reviewed local commit, without pushing.");
                    }

                    if (body.Push)
                    {
                        CheckToken(body.PreviewToken, (await git.PreviewPublishAsync(path, null, ct).ConfigureAwait(false)).PreviewToken);
                    }

                    sha = body.Scope switch
                    {
                        "all" => (await git.CommitAllAsync(path, body.Message ?? "", body.AmendHead, ct).ConfigureAwait(false)).Sha,
                        "staged" => (await git.CommitStagedAsync(path, body.Message ?? "", body.AmendHead, ct).ConfigureAwait(false)).Sha,
                        _ => throw new GitOperationException("invalid_scope", "Choose staged files or all changes."),
                    };
                    if (body.Push)
                    {
                        try
                        {
                            await git.PushAsync(path, null, false, null, ct).ConfigureAwait(false);
                        }
                        catch (GitOperationException ex)
                        {
                            pushError = ex.Message;
                        }
                    }

                    break;
                case "sync":
                case "pull":
                    var (preview, tip) = await SyncPreviewAsync(t, ct).ConfigureAwait(false);
                    if (key == "sync")
                    {
                        CheckToken(body.Token, preview.Token);
                    }

                    if (preview.Diverged && key == "sync" && body.AllowMergeCommit)
                    {
                        // The user saw both sides. A conflict aborts the merge, so nothing is pushed then.
                        await git.SyncFromBaseAsync(path, tip, "merge", false, ct).ConfigureAwait(false);
                        await git.PushAsync(path, null, false, null, ct).ConfigureAwait(false);
                        break;
                    }

                    if (preview.Diverged)
                    {
                        throw new GitOperationException("diverged", "Both sides have changes. Resolve the divergence first.");
                    }

                    if (preview.Incoming > 0)
                    {
                        await git.FastForwardAsync(path, tip, ct).ConfigureAwait(false);
                    }
                    else if (key == "sync" && preview.Outgoing > 0)
                    {
                        await git.PushAsync(path, null, false, null, ct).ConfigureAwait(false);
                    }

                    break;
                case "updateFromBase":
                    var basis = GitService.FindBase(await git.GetBranchesAsync(path, p.DefaultBaseBranch, ct).ConfigureAwait(false));
                    if (basis?.Remote is { } upstream)
                    {
                        await git.FetchAsync(path, upstream.Remote, ct).ConfigureAwait(false);
                    }

                    await git.SyncFromBaseAsync(path, basis?.Remote?.Ref ?? state.Base, "merge", false, ct).ConfigureAwait(false);
                    break;
                case "resolve-local":
                case "continue-resolution":
                case "abort-resolution":
                    if (t.Locked is not null)
                    {
                        throw new GitOperationException("locked", t.Locked);
                    }

                    if (key == "resolve-local")
                    {
                        await git.StartResolutionAsync(path, body.Branch ?? "", body.PreviewToken, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await git.FinishResolutionAsync(path, body.Expected, key == "abort-resolution", ct).ConfigureAwait(false);
                    }

                    break;
                case "merge":
                    var (merge, target, targetSha) = await PreviewAsync(p, t, ct).ConfigureAwait(false);
                    CheckToken(body.Token, merge.Token);
                    if (target.Path != folders[1].Path || !(await git.GetStatusAsync(target.Path, ct).ConfigureAwait(false)).IsClean ||
                        !merge.CanMerge || (!merge.FastForward && !body.AllowMergeCommit))
                    {
                        throw new GitOperationException("merge_blocked", "Review the source and target again.");
                    }

                    await git.MergeAsync(target.Path, t.Branch!, new GitService.MergeExpectation(target.Branch!, targetSha, t.HeadSha,
                        !body.AllowMergeCommit), ct).ConfigureAwait(false);
                    break;
                case "removeWorktree":
                    if (body.DeleteMergedBranch && !state.Merged)
                    {
                        throw new GitOperationException("unmerged", "Keep this branch until it is merged.");
                    }

                    var cleanup = await worktrees.CleanupAsync(p.RepoPath, path, t.Branch, body.DeleteMergedBranch, p.DefaultBaseBranch, ct).ConfigureAwait(false);
                    if (cleanup.WorktreeRemoved && t.TicketId is not null)
                    {
                        await tickets.WorktreeRemovedAsync(t.TicketId, cleanup.BranchDeleted, ct).ConfigureAwait(false);
                    }

                    break;
                default:
                    throw new GitOperationException("invalid_action", "Unknown Git operation.");
            }

            if (key != "removeWorktree" && t.TicketId is not null)
            {
                await tickets.DeliveryChangedAsync(t.TicketId, key == "merge" ? true : null, ct).ConfigureAwait(false);
            }
        }

        if (key == "removeWorktree")
        {
            return await ListAsync(p, ct).ConfigureAwait(false);
        }

        if (action is "create" or "switch")
        {
            var current = (await ListAsync(p, ct).ConfigureAwait(false)).Single(c => c.Path == t.Path);
            return await StateAsync(p, current, ct).ConfigureAwait(false);
        }

        state = await StateAsync(p, await FindAsync(p, id, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        return sha is null ? state : new CheckoutCommitResult(sha, state, pushError);
    }
}
