using System.Globalization;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Modules.Git;

/// <summary>The project's base: the local branch merges go into and the remote branch it follows. One of the two may be missing.</summary>
internal sealed record BaseBranch(string Name, BranchInfo? Local, RemoteBranchInfo? Remote);

/// <summary>Base targeting, upstream tracking and fast-forward pulls for one checkout (D26).</summary>
internal sealed partial class GitService
{
    private const string LocalPrefix = "refs/heads/";

    /// <summary>Branch name without the prefix Git adds when a tag has the same name.</summary>
    internal static string PlainName(BranchInfo branch) => branch.Ref[LocalPrefix.Length..];

    internal static BranchInfo? FindLocal(BranchList branches, string? name) =>
        name is null ? null : branches.Local.FirstOrDefault(b => b.Ref == LocalPrefix + name);

    /// <summary>The default base of <paramref name="branches"/>, or <paramref name="name"/>; null when that is not a branch.</summary>
    internal static BaseBranch? FindBase(BranchList branches, string? name = null)
    {
        var fullName = name is null ? branches.DefaultBaseRef : null;
        var local = branches.Local.FirstOrDefault(b => fullName is null ? b.Name == name || PlainName(b) == name : b.Ref == fullName);

        if (local is not null)
        {
            return new BaseBranch(PlainName(local), local, branches.Remote.FirstOrDefault(r => r.Name == local.Upstream));
        }

        var remote = branches.Remote.FirstOrDefault(r => fullName is null ? r.Name == name : r.Ref == fullName);

        if (remote is null)
        {
            return null;
        }

        local = FindLocal(branches, remote.ShortName) ?? branches.Local.FirstOrDefault(b => b.Upstream == remote.Name);
        return new BaseBranch(local is null ? remote.ShortName : PlainName(local), local, remote);
    }

    private static void RequireTarget(string folder, string branch, string? expected)
    {
        if (expected is not null && !string.Equals(branch, expected, StringComparison.Ordinal))
        {
            throw new GitOperationException("target_changed", $"{folder} is on '{branch}' now, not on '{expected}'. Refresh and try again.");
        }
    }

    /// <summary>
    /// Whether the branch is already part of one of the bases, on this computer or on the remote. A branch without commits of its
    /// own is not merged. Null when the branch or every base is unknown.
    /// </summary>
    internal static async Task<bool?> IsMergedAsync(string repo, BranchList branches, string? branch, IEnumerable<BaseBranch?> bases, string? startSha,
        CancellationToken ct = default)
    {
        if (FindLocal(branches, branch) is not { } source)
        {
            return null;
        }

        var tips = bases
            .Where(b => b is not null && b.Local?.Ref != source.Ref)
            .SelectMany(b => new[] { (Ref: b!.Local?.Ref, Sha: b.Local?.Sha), (b.Remote?.Ref, b.Remote?.Sha) })
            .Where(t => t.Ref is not null)
            .Distinct()
            .ToList();

        if (tips.Count == 0)
        {
            return null;
        }

        if (source.Sha == startSha)
        {
            return false;
        }

        if (tips.Any(t => t.Sha == source.Sha))
        {
            return true;
        }

        var containing = await GitRunner
            .RunAsync(repo, ["for-each-ref", "--contains", source.Sha, "--format=%(refname)", .. tips.Select(t => t.Ref!)], readOnly: true, ct: ct)
            .ConfigureAwait(false);
        return containing.Ok && !string.IsNullOrWhiteSpace(containing.Stdout);
    }

    /// <summary>A detached HEAD whose commits no branch, tag or remote keeps: removing the folder would lose them.</summary>
    internal static async Task<bool> HasUnreachableCommitsAsync(string repo, string headSha, CancellationToken ct = default)
    {
        var containing = await GitRunner
            .RunAsync(repo, ["for-each-ref", "--contains", headSha, "--format=%(refname)"], readOnly: true, ct: ct)
            .ConfigureAwait(false);
        // The hidden refs of an agent team go away with its run, so they keep nothing for the user.
        return !containing.Ok || !containing.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(name => !name.StartsWith(TeamGitNames.RefPrefix, StringComparison.Ordinal));
    }

    internal static async Task<string?> TreeOfAsync(string repo, string commit, CancellationToken ct = default)
    {
        var tree = await GitRunner
            .RunAsync(repo, ["rev-parse", "--verify", "--quiet", "--end-of-options", commit + "^{tree}"], readOnly: true, ct: ct)
            .ConfigureAwait(false);
        return tree.Ok ? tree.Stdout.Trim() : null;
    }

    /// <summary>The remote a first push would go to, or null without a remote.</summary>
    internal async Task<string?> DefaultRemoteAsync(string repo, CancellationToken ct = default) =>
        DefaultRemote(await GetRemotesAsync(repo, ct).ConfigureAwait(false));

    internal Task<IReadOnlyList<string>> RemotesAsync(string repo, CancellationToken ct) => GetRemotesAsync(repo, ct);

    /// <summary>Follows an existing remote branch. Nothing is pushed.</summary>
    public async Task TrackAsync(string repo, string branch, string remoteBranch, CancellationToken ct = default)
    {
        var branches = await GetBranchesAsync(repo, ct).ConfigureAwait(false);
        var upstream = branches.Remote.FirstOrDefault(r => r.Name == remoteBranch)
            ?? throw new GitOperationException("unknown_ref", $"Remote branch '{remoteBranch}' was not found. Fetch and try again.");

        try
        {
            await GitRunner
                .RunCheckedAsync(repo, ["branch", "--set-upstream-to=" + upstream.Ref, branch], "track_failed", ct: ct)
                .ConfigureAwait(false);
        }
        finally
        {
            _cache.InvalidateRepository(repo);
        }
    }

    /// <summary>Drops what is known about a folder after its files were changed without Git.</summary>
    internal void Forget(string repo) => _cache.Invalidate(repo);

    /// <summary>Stops following the remote branch. The branch, its commits and the remote stay as they are.</summary>
    internal async Task StopTrackingAsync(string repo, string branch, CancellationToken ct)
    {
        try
        {
            await GitRunner.RunCheckedAsync(repo, ["branch", "--unset-upstream", branch], "track_failed", ct: ct).ConfigureAwait(false);
        }
        finally
        {
            _cache.InvalidateRepository(repo);
        }
    }

    /// <summary>Commits only here and only there.</summary>
    internal static async Task<(int Ahead, int Behind)> CompareTipsAsync(string repo, string here, string there, CancellationToken ct)
    {
        var output = await GitRunner.RunCheckedAsync(repo, ["rev-list", "--left-right", "--count", "--end-of-options", $"{here}...{there}"],
            "compare_failed", readOnly: true, ct: ct).ConfigureAwait(false);
        var counts = output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return (int.Parse(counts[0], CultureInfo.InvariantCulture), int.Parse(counts[1], CultureInfo.InvariantCulture));
    }

    /// <summary>Fetches the remote of the current upstream and returns the branch with fresh ahead and behind counts.</summary>
    internal async Task<(BranchInfo Branch, string UpstreamSha)> FetchUpstreamAsync(string repo, string branch, CancellationToken ct = default)
    {
        var before = RequireUpstream(await GetBranchesAsync(repo, ct).ConfigureAwait(false), branch);

        if (before.Upstream.Remote is { } remote)
        {
            await FetchAsync(repo, remote, ct).ConfigureAwait(false);
        }

        var after = RequireUpstream(await GetBranchesAsync(repo, ct).ConfigureAwait(false), branch);
        return (after.Branch, after.Upstream.Sha);
    }

    private static (BranchInfo Branch, (string? Remote, string Sha) Upstream) RequireUpstream(BranchList branches, string name)
    {
        var branch = FindLocal(branches, name) ?? throw new GitOperationException("unknown_ref", $"Branch '{name}' does not exist.");

        if (branch.Upstream is null)
        {
            throw new GitOperationException("no_upstream", $"'{name}' has no upstream branch.");
        }

        var remote = branches.Remote.FirstOrDefault(r => r.Name == branch.Upstream);
        var sha = remote?.Sha ?? branches.Local.FirstOrDefault(b => b.Name == branch.Upstream)?.Sha;

        if (branch.UpstreamGone || sha is null)
        {
            throw new GitOperationException("upstream_gone", $"{branch.Upstream} no longer exists.");
        }

        return (branch, (remote?.Remote, sha));
    }

    internal static void RequireSameLine(BranchInfo branch)
    {
        if (branch is { Ahead: > 0, Behind: > 0 })
        {
            throw new GitOperationException("diverged",
                $"This branch and {branch.Upstream} both have new commits ({branch.Ahead} here, {branch.Behind} there). Merge them in your terminal.");
        }
    }

    /// <summary>Moves the current branch forward to <paramref name="sha"/>. Git refuses when that would overwrite changed files.</summary>
    internal async Task FastForwardAsync(string repo, string sha, CancellationToken ct = default)
    {
        await RefreshIndexAsync(repo, await GetStatusAsync(repo, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

        try
        {
            var merge = await GitRunner.RunAsync(repo, ["merge", "--ff-only", sha], GitRunner.HookTimeout, ct: ct).ConfigureAwait(false);

            if (merge.Ok)
            {
                return;
            }

            var output = redactor.Redact((merge.Stdout + "\n" + merge.Stderr).Trim());

            if (output.Contains("would be overwritten", StringComparison.OrdinalIgnoreCase))
            {
                throw new GitOperationException("dirty", "Your uncommitted changes would be overwritten. Commit them first.", output);
            }

            throw new GitOperationException("pull_failed", redactor.Redact(merge.Message), output);
        }
        finally
        {
            _cache.InvalidateRepository(repo);
        }
    }

    internal async Task CreateBranchAsync(string repo, string? branch, CancellationToken ct)
    {
        var name = await GitRefs.ValidateBranchNameAsync(repo, branch, ct).ConfigureAwait(false);
        await GitRunner.RunCheckedAsync(repo, ["switch", "-c", name], "switch_failed", ct: ct).ConfigureAwait(false);
        _cache.InvalidateRepository(repo);
    }

    internal sealed record StashEntry(string Sha, string Subject);

    internal static async Task<List<StashEntry>> StashesAsync(string repo, CancellationToken ct)
    {
        var output = await GitRunner.RunCheckedAsync(repo, ["stash", "list", "--format=%H%x09%s"], "stash_failed", readOnly: true, ct: ct).ConfigureAwait(false);
        return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r').Split('\t', 2))
            .Select(parts => new StashEntry(parts[0], parts.ElementAtOrDefault(1) ?? ""))];
    }

    internal async Task ChangeStashAsync(string repo, string? sha, string? message, CancellationToken ct)
    {
        var status = await GetStatusAsync(repo, ct).ConfigureAwait(false);
        if (sha is not null && (!status.IsClean || !(await StashesAsync(repo, ct).ConfigureAwait(false)).Exists(s => s.Sha == sha)))
        {
            throw new GitOperationException("unavailable", "Apply an existing stash to a clean checkout.");
        }

        if (sha is not null)
        {
            await RefreshIndexAsync(repo, status, ct).ConfigureAwait(false);
        }

        try
        {
            string[] args = sha is not null ? ["stash", "apply", sha] :
                string.IsNullOrWhiteSpace(message) ? ["stash", "push", "--include-untracked"] :
                ["stash", "push", "--include-untracked", "--message", message];
            await GitRunner.RunCheckedAsync(repo, args, "stash_failed", ct: ct).ConfigureAwait(false);
        }
        finally
        {
            _cache.InvalidateRepository(repo);
        }
    }
}
