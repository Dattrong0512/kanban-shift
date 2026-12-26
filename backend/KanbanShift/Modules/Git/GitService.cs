using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Modules.Git;

/// <summary>Status, branches, fetch, switch, stage/unstage, publish/push, commit and merge for one working tree (D26).</summary>
internal sealed partial class GitService(SecretRedactor redactor, WorkspaceGitCache? cache = null)
{
    private const int MaxSecretWarnings = 10;

    private readonly WorkspaceGitCache _cache = cache ?? new WorkspaceGitCache();

    private sealed record PublishPlan(PublishPreview Preview, string[] PushArgs);

    public async Task<string?> GetCurrentBranchAsync(string repo, CancellationToken ct = default)
    {
        if (_cache.TryReadCurrentBranchFast(repo, out var branch))
        {
            return branch;
        }

        if (_cache.TryGetHead(repo, out var head))
        {
            return head.Branch;
        }

        var status = await GetStatusAsync(repo, ct).ConfigureAwait(false);
        return status.Branch;
    }

    /// <summary>Always a new read: one that already runs may have passed the file that just changed, and commit, switch and merge decide by this.</summary>
    public async Task<WorkingTreeStatus> GetStatusAsync(string repo, CancellationToken ct = default)
    {
        var generation = _cache.GetGeneration(repo);
        var output = await GitRunner
            .RunCheckedAsync(repo, ["status", "--porcelain=v2", "-z", "--branch", "--untracked-files=all"], "status_failed", readOnly: true, ct: ct)
            .ConfigureAwait(false);

        var lastFetch = await GetLastFetchTimeAsync(repo, ct).ConfigureAwait(false);
        var remotes = await GetRemotesAsync(repo, ct).ConfigureAwait(false);
        var parsed = GitStatusParser.Parse(output, lastFetch, remotes.Count > 0);
        var (changes, hasStatOnlyChanges) = await WithoutStatOnlyChangesAsync(repo, parsed.Files, ct).ConfigureAwait(false);
        var files = changes
            .Select(f => GitRefs.IsNestedRepository(repo, f.Path) ? f with { IsNestedRepository = true } : f)
            .ToList();
        var status = parsed with { Files = files, HasStatOnlyChanges = hasStatOnlyChanges };
        WarmCacheFromStatus(repo, generation, status);
        return status;
    }

    /// <summary>
    /// Git status calls a file modified when its size differs from the index, even when the content is the same after line-ending
    /// conversion. Git diff compares the content, so files it does not list have nothing to show, stage or commit.
    /// </summary>
    private static async Task<(IReadOnlyList<FileChange> Files, bool HasStatOnlyChanges)> WithoutStatOnlyChangesAsync(
        string repo,
        IReadOnlyList<FileChange> files,
        CancellationToken ct)
    {
        static bool IsEdit(FileChange file) =>
            file is { WorktreeStatus: 'M', Submodule: false, Kind: FileChangeKind.Staged or FileChangeKind.Unstaged };

        if (!files.Any(IsEdit) || await ListWorktreeChangesAsync(repo, ct).ConfigureAwait(false) is not { } changed)
        {
            return (files, false);
        }

        var kept = new List<FileChange>(files.Count);
        var found = false;

        foreach (var file in files)
        {
            if (!IsEdit(file) || changed.Contains(file.Path))
            {
                kept.Add(file);
                continue;
            }

            found = true;

            if (file.Kind == FileChangeKind.Staged)
            {
                kept.Add(file with { WorktreeStatus = '.' });
            }
        }

        return (kept, found);
    }

    /// <summary>The tracked files whose content or mode differs from the index; null when Git cannot tell.</summary>
    internal static async Task<IReadOnlySet<string>?> ListWorktreeChangesAsync(string repo, CancellationToken ct)
    {
        var diff = await GitRunner
            .RunAsync(repo, ["diff", "--name-only", "-z", "--ignore-submodules=none", "--"], readOnly: true, ct: ct)
            .ConfigureAwait(false);
        return diff.Ok ? diff.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal) : null;
    }

    /// <summary>
    /// Records the current size and time of files without a content change, so that Git does not refuse the user's next command
    /// for changes that do not exist. The staged content stays the same.
    /// </summary>
    internal async Task RefreshIndexAsync(string repo, WorkingTreeStatus status, CancellationToken ct)
    {
        if (!status.HasStatOnlyChanges || status.HasTrackedChanges)
        {
            return;
        }

        try
        {
            // When this fails, Git explains the refusal of the command that follows.
            _ = await GitRunner.RunAsync(repo, ["add", "--update", "--", "."], ct: ct).ConfigureAwait(false);
        }
        finally
        {
            _cache.Invalidate(repo);
        }
    }

    private void WarmCacheFromStatus(string repo, long generation, WorkingTreeStatus status)
    {
        _cache.SetHead(repo, generation, status.Branch, status.Detached, status.HeadSha, status.HasCommits);

        var untracked = new HashSet<string>(StringComparer.Ordinal);
        var statusFlags = new Dictionary<string, WorkspaceGitCache.FileStatusFlags>(StringComparer.Ordinal);
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        var hasUnstagedDelete = false;
        var hasStagedAdd = false;

        foreach (var file in status.Files)
        {
            if (file.Kind == FileChangeKind.Untracked)
            {
                untracked.Add(file.Path);
                continue;
            }

            statusFlags.TryGetValue(file.Path, out var existing);
            var staged = existing.Staged || file.Kind == FileChangeKind.Staged;
            var unstaged = existing.Unstaged || file.Kind == FileChangeKind.Unstaged;
            var conflicted = existing.Conflicted || file.Kind == FileChangeKind.Conflicted;
            statusFlags[file.Path] = new WorkspaceGitCache.FileStatusFlags(staged, unstaged, conflicted);

            if (file.IndexStatus == 'R' && file.OriginalPath is not null)
            {
                renames[file.Path] = file.OriginalPath;
            }

            if (file.WorktreeStatus == 'D')
            {
                hasUnstagedDelete = true;
            }

            if (file.IndexStatus == 'A')
            {
                hasStagedAdd = true;
            }
        }

        _cache.SetUntrackedFiles(repo, generation, untracked);
        _cache.SetStatusFlags(repo, generation, statusFlags);

        if (!(hasUnstagedDelete && hasStagedAdd))
        {
            var baseRevision = status.HasCommits ? "HEAD" : GitDiffService.EmptyTree;
            _cache.SetRenameMap(repo, generation, baseRevision, renames);
        }
    }

    public Task<BranchList> GetBranchesAsync(string repo, CancellationToken ct = default) =>
        GetBranchesAsync(repo, null, ct);

    public Task<BranchList> GetBranchesAsync(string repo, string? preferredBase, CancellationToken ct = default)
    {
        var key = string.IsNullOrWhiteSpace(preferredBase) ? "branches" : "branches:" + preferredBase.Trim();
        return _cache.CoalesceAsync(repo, key, innerCt => ComputeBranchesAsync(repo, preferredBase, innerCt), ct);
    }

    internal static async Task<BranchList> ComputeBranchesAsync(string repo, string? preferredBase, CancellationToken ct)
    {
        const string format = "%(refname)%00%(refname:short)%00%(upstream:short)%00%(upstream:track,nobracket)%00%(HEAD)%00"
            + "%(worktreepath)%00%(committerdate:unix)%00%(symref)%00%(objectname)%00%(subject)";

        var output = await GitRunner
            .RunCheckedAsync(repo, ["for-each-ref", "--format=" + format, "refs/heads", "refs/remotes"], "branches_failed", readOnly: true, ct: ct)
            .ConfigureAwait(false);

        var local = new List<BranchInfo>();
        var remote = new List<RemoteBranchInfo>();
        string? current = null;
        string? originHead = null;

        // Full ref name to the shortest name that means only this branch: "heads/main" when a tag is called "main" too.
        var branchNames = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.TrimEnd('\r').Split('\0');

            if (f.Length < 10)
            {
                continue;
            }

            var refName = f[0];
            var shortName = f[1];

            if (refName.StartsWith("refs/heads/", StringComparison.Ordinal))
            {
                var (ahead, behind, gone) = ParseTrack(f[3]);
                var isCurrent = f[4] == "*";
                branchNames[refName] = shortName;

                if (isCurrent)
                {
                    current = shortName;
                }

                local.Add(new BranchInfo(
                    shortName,
                    isCurrent,
                    f[2].Length > 0 ? f[2] : null,
                    ahead,
                    behind,
                    gone,
                    f[5].Length > 0 ? f[5].Replace('/', Path.DirectorySeparatorChar) : null,
                    long.TryParse(f[6], out var at) ? at * 1000 : 0,
                    f[9])
                {
                    Ref = refName,
                    Sha = f[8],
                });
            }
            else if (refName == "refs/remotes/origin/HEAD" && f[7].Length > 0)
            {
                originHead = f[7];
            }
            else if (refName.StartsWith("refs/remotes/", StringComparison.Ordinal) && f[7].Length == 0)
            {
                // "origin/feature/x" → remote "origin", branch "feature/x". Symbolic refs (origin/HEAD) are skipped.
                var slash = shortName.IndexOf('/', StringComparison.Ordinal);

                if (slash <= 0)
                {
                    continue;
                }

                branchNames[refName] = shortName;
                remote.Add(new RemoteBranchInfo(shortName, shortName[..slash], shortName[(slash + 1)..], false)
                {
                    Ref = refName,
                    Sha = f[8],
                });
            }
        }

        var localNames = local.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        var tracked = local.Where(b => b.Upstream is not null).Select(b => b.Upstream!).ToHashSet(StringComparer.Ordinal);
        var remoteWithFlags = remote
            .Select(r => r with { HasLocal = tracked.Contains(r.Name) || localNames.Contains(r.ShortName) })
            .ToList();

        // The list above usually answers this; Git is asked again only for a base that is not a branch.
        string? FindBranch(string name) =>
            branchNames.GetValueOrDefault(name) ?? (branchNames.ContainsValue(name)
                ? name
                : branchNames.GetValueOrDefault("refs/heads/" + name) ?? branchNames.GetValueOrDefault("refs/remotes/" + name));

        var preferred = preferredBase?.Trim();
        var defaultBase = string.IsNullOrEmpty(preferred) ? null : FindBranch(preferred);
        if (defaultBase is null && preferred is { Length: > 0 and <= 250 } && !preferred.StartsWith('-'))
        {
            var commit = await GitRunner.RunAsync(repo, ["rev-parse", "--verify", "--quiet", "--end-of-options", preferred + "^{commit}"],
                readOnly: true, ct: ct).ConfigureAwait(false);
            if (commit.Ok)
            {
                defaultBase = preferred;
            }
        }

        var orderedLocal = local.OrderByDescending(b => b.IsCurrent).ThenByDescending(b => b.CommittedAt).ToList();
        defaultBase ??= (originHead is null ? null : branchNames.GetValueOrDefault(originHead))
            ?? DefaultBaseNames.Select(FindBranch).FirstOrDefault(found => found is not null)
            ?? orderedLocal.FirstOrDefault()?.Name ?? remote.FirstOrDefault()?.Name;

        return new BranchList(current, orderedLocal, remoteWithFlags, defaultBase)
        {
            DefaultBaseRef = branchNames.FirstOrDefault(b => b.Value == defaultBase).Key,
        };
    }

    private static readonly string[] DefaultBaseNames = ["main", "master", "origin/main", "origin/master"];

    /// <summary>On-demand fetch of one remote or all of them (never polled). Only remote refs change.</summary>
    public async Task FetchAsync(string repo, string? remote = null, CancellationToken ct = default)
    {
        try
        {
            await GitRunner
                .RunCheckedAsync(repo, ["fetch", "--prune", "--quiet", remote ?? "--all"], "fetch_failed", GitRunner.NetworkTimeout, ct: ct)
                .ConfigureAwait(false);
        }
        finally
        {
            _cache.InvalidateRepository(repo);
        }
    }

    /// <summary>
    /// Switches the main working tree to a local branch, or creates a local tracking branch for a remote one.
    /// Refuses when tracked files are modified (no auto stash) or the branch is checked out in another worktree.
    /// </summary>
    public async Task<WorkingTreeStatus> SwitchAsync(string repo, string branch, string? fromRemote, CancellationToken ct = default)
    {
        var status = await GetStatusAsync(repo, ct).ConfigureAwait(false);

        if (status.HasTrackedChanges)
        {
            throw new GitOperationException("dirty", "Commit or discard your changes before switching branches. KanbanShift never stashes for you.");
        }

        await RefreshIndexAsync(repo, status, ct).ConfigureAwait(false);

        if (fromRemote is not null)
        {
            var branches = await GetBranchesAsync(repo, ct).ConfigureAwait(false);
            var remoteBranch = branches.Remote.FirstOrDefault(r => r.Name == fromRemote)
                ?? throw new GitOperationException("unknown_ref", $"Remote branch '{fromRemote}' was not found. Refresh to fetch.");

            var localName = await GitRefs.ValidateBranchNameAsync(repo, branch, ct).ConfigureAwait(false);

            if (FindLocal(branches, localName) is not null)
            {
                throw new GitOperationException("branch_exists", $"A local branch '{localName}' already exists.");
            }

            await GitRunner
                .RunCheckedAsync(repo, ["switch", "--create", localName, "--track", remoteBranch.Name], "switch_failed", ct: ct)
                .ConfigureAwait(false);
        }
        else
        {
            var name = await GitRefs.ValidateBranchNameAsync(repo, branch, ct).ConfigureAwait(false);
            var branches = await GetBranchesAsync(repo, ct).ConfigureAwait(false);
            var target = FindLocal(branches, name)
                ?? throw new GitOperationException("unknown_ref", $"Branch '{name}' does not exist.");

            var root = Path.GetFullPath(repo).TrimEnd(Path.DirectorySeparatorChar);

            if (target.WorktreePath is not null && !string.Equals(Path.GetFullPath(target.WorktreePath).TrimEnd(Path.DirectorySeparatorChar), root, StringComparison.OrdinalIgnoreCase))
            {
                throw new GitOperationException("checked_out_elsewhere", $"'{name}' is checked out in another worktree: {target.WorktreePath}");
            }

            await GitRunner.RunCheckedAsync(repo, ["switch", name], "switch_failed", ct: ct).ConfigureAwait(false);
        }

        _cache.Invalidate(repo);
        return await GetStatusAsync(repo, ct).ConfigureAwait(false);
    }

    public async Task<PublishPreview> PreviewPublishAsync(string repo, string? remoteOverride, CancellationToken ct = default) =>
        (await BuildPublishPlanAsync(repo, remoteOverride, ct).ConfigureAwait(false)).Preview;

    private async Task<PublishPlan> BuildPublishPlanAsync(string repo, string? remoteOverride, CancellationToken ct)
    {
        var status = await GetStatusAsync(repo, ct).ConfigureAwait(false);

        if (status.Branch is null)
        {
            throw new GitOperationException("detached", "Check out a branch before publishing.");
        }

        if (!status.HasCommits)
        {
            throw new GitOperationException("no_commits", "Make a first commit before publishing.");
        }

        var (remote, upstreamRemote) = await ResolveRemoteAsync(repo, status, remoteOverride, ct).ConfigureAwait(false);
        var useUpstream = status.Upstream is not null && string.Equals(upstreamRemote, remote, StringComparison.Ordinal);
        var upstreamGone = false;
        if (useUpstream)
        {
            var (_, upstreamRef) = await ResolveUpstreamTargetAsync(repo, status.Branch, remote, ct).ConfigureAwait(false);
            upstreamGone = !(await GitRunner.RunAsync(repo, ["show-ref", "--verify", "--quiet", upstreamRef], readOnly: true, ct: ct).ConfigureAwait(false)).Ok;
            useUpstream = !upstreamGone;
        }

        var remoteRef = $"refs/remotes/{remote}/{status.Branch}";
        var exists = await GitRunner.RunAsync(repo, ["show-ref", "--verify", "--quiet", remoteRef], readOnly: true, ct: ct).ConfigureAwait(false);

        // Commits that the target remote does not have yet.
        string[] rangeArgs = useUpstream
            ? ["@{upstream}..HEAD"]
            : exists.Ok
                ? [$"{remoteRef}..HEAD"]
                : ["HEAD", "--not", $"--remotes={remote}"];
        var count = await GitRunner.RunAsync(repo, ["rev-list", "--count", .. rangeArgs], readOnly: true, ct: ct).ConfigureAwait(false);
        if (!count.Ok || !int.TryParse(count.Stdout.Trim(), out var commitsToPush))
        {
            var detail = string.IsNullOrWhiteSpace(count.Stderr) ? count.Stdout.Trim() : count.Stderr.Trim();
            throw new GitOperationException(
                "rev_list_failed",
                "Could not determine how many commits are waiting to be pushed. Fetch or check the branch upstream first.",
                string.IsNullOrWhiteSpace(detail) ? null : detail);
        }

        string remoteBranch;
        var remoteBranchExists = exists.Ok;
        if (useUpstream)
        {
            (remoteBranch, remoteRef) = await ResolveUpstreamTargetAsync(repo, status.Branch, remote, ct).ConfigureAwait(false);
            remoteBranchExists = (await GitRunner.RunAsync(repo, ["show-ref", "--verify", "--quiet", remoteRef], readOnly: true, ct: ct).ConfigureAwait(false)).Ok;
        }
        else
        {
            remoteBranch = status.Branch;
        }

        var (warnings, secretScanFailed) = await ScanOutgoingForSecretsAsync(repo, rangeArgs, ct).ConfigureAwait(false);

        var targetRef = $"refs/heads/{remoteBranch}";
        var refspec = $"refs/heads/{status.Branch}:{targetRef}";
        string command;
        string[] pushArgs;
        if (useUpstream)
        {
            command = string.Equals(status.Branch, remoteBranch, StringComparison.Ordinal)
                ? "git push"
                : $"git push {remote} {status.Branch}:{remoteBranch}";
            pushArgs = ["push", "--", remote, refspec];
        }
        else if (status.Upstream is null || upstreamGone)
        {
            command = $"git push -u {remote} {status.Branch}";
            pushArgs = ["push", "--set-upstream", "--", remote, refspec];
        }
        else
        {
            command = $"git push {remote} {status.Branch}";
            pushArgs = ["push", "--", remote, refspec];
        }

        var previewToken = ComputePreviewToken(status.HeadSha ?? "", remote, targetRef, rangeArgs, commitsToPush, secretScanFailed, warnings);
        var preview = new PublishPreview(status.Branch, remote, useUpstream, remoteBranchExists, commitsToPush, command, warnings)
        {
            SecretScanFailed = secretScanFailed,
            PreviewToken = previewToken,
        };
        return new PublishPlan(preview, pushArgs);
    }

    /// <summary>
    /// <c>git push -u &lt;remote&gt; &lt;branch&gt;</c> the first time, plain <c>git push</c> afterwards, or
    /// <c>git push &lt;remote&gt; &lt;branch&gt;</c> when overriding an existing upstream remote. Never forced (D26).
    /// Outgoing commits that look like they contain secrets need <paramref name="acknowledgeSecrets"/> bound to <paramref name="previewToken"/>.
    /// </summary>
    public async Task<PushResult> PushAsync(
        string repo,
        string? remoteOverride,
        bool acknowledgeSecrets,
        string? previewToken = null,
        CancellationToken ct = default)
    {
        var plan = await BuildPublishPlanAsync(repo, remoteOverride, ct).ConfigureAwait(false);
        var preview = plan.Preview;

        var needsAcknowledgement = preview.SecretScanFailed || preview.SecretWarnings.Count > 0;
        if (needsAcknowledgement && !acknowledgeSecrets)
        {
            if (preview.SecretScanFailed)
            {
                throw new GitOperationException(
                    "secret_scan_failed",
                    "Could not scan outgoing commits for secrets. Review your commits before pushing.",
                    string.Join('\n', preview.SecretWarnings));
            }

            throw new GitOperationException(
                "secrets_detected",
                "The commits to push look like they contain secrets. Review them first.",
                string.Join('\n', preview.SecretWarnings));
        }

        if (needsAcknowledgement && !string.Equals(previewToken, preview.PreviewToken, StringComparison.Ordinal))
        {
            throw new GitOperationException(
                "preview_stale",
                "Outgoing commits or secret warnings changed since you reviewed them. Refresh the preview and confirm again before pushing.");
        }

        if (!string.IsNullOrEmpty(previewToken) && !string.Equals(previewToken, preview.PreviewToken, StringComparison.Ordinal))
        {
            throw new GitOperationException(
                "preview_stale",
                "Outgoing commits or the push target changed since the preview. Refresh and try again.");
        }

        var result = await GitRunner.RunAsync(repo, plan.PushArgs, GitRunner.NetworkTimeout, ct: ct).ConfigureAwait(false);
        _cache.InvalidateRepository(repo);

        if (!result.Ok)
        {
            var rejected = result.Stderr.Contains("[rejected]", StringComparison.Ordinal) || result.Stderr.Contains("non-fast-forward", StringComparison.Ordinal);
            var code = rejected ? "push_rejected" : "push_failed";
            var message = rejected ? "The remote has commits you do not have. Pull or rebase in your terminal, then push again (no force push)." : result.Message;
            throw new GitOperationException(code, message, result.Stderr);
        }

        return new PushResult(preview.Branch, preview.Remote, result.Stderr.Trim());
    }

    /// <summary>
    /// Commits exactly the selected paths (staged or not, including new and deleted files). Repository hooks run (no --no-verify).
    /// </summary>
    public async Task<CommitResult> CommitAsync(string repo, string message, IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        RequireMessage(message);
        await RequireResolvedIndexAsync(repo, ct).ConfigureAwait(false);

        if (paths.Count == 0)
        {
            throw new GitOperationException("nothing_selected", "Select at least one file to commit.");
        }

        var relative = paths.Select(p => GitRefs.NormalizeRelativePath(repo, p)).Distinct(StringComparer.Ordinal).ToList();
        var (stagePaths, commitPaths) = await ExpandRenamePathsAsync(repo, relative, ct).ConfigureAwait(false);

        // From here on the user's action finishes, even when the browser goes away.
        ct = CancellationToken.None;

        // Stage new/modified/deleted versions of paths present in the index or working tree, then commit only the selected paths.
        try
        {
            if (stagePaths.Count > 0)
            {
                await GitRunner
                    .RunCheckedAsync(repo, ["add", "--all", "--", .. stagePaths], "stage_failed", literalPathspecs: true, ct: ct)
                    .ConfigureAwait(false);
            }

            await RequireMarkerFreeAsync(repo, commitPaths, ct).ConfigureAwait(false);
            var commit = await GitRunner
                .RunAsync(repo, ["commit", "--quiet", "--message", message.Trim(), "--", .. commitPaths], GitRunner.HookTimeout, literalPathspecs: true, ct: ct)
                .ConfigureAwait(false);

            if (!commit.Ok)
            {
                var output = (commit.Stdout + "\n" + commit.Stderr).Trim();
                throw new GitOperationException("commit_failed", "The commit did not go through (a pre-commit hook may have failed).", output);
            }

            var sha = await GitRunner.RunCheckedAsync(repo, ["rev-parse", "HEAD"], "commit_failed", readOnly: true, ct: ct).ConfigureAwait(false);
            var summary = message.Trim().Split('\n')[0];
            return new CommitResult(sha.Trim(), summary, (commit.Stdout + commit.Stderr).Trim());
        }
        finally
        {
            _cache.Invalidate(repo);
        }
    }

    /// <summary>Stages explicit relative file or folder paths (<c>git add --</c>). Runs only on explicit user action (D26).</summary>
    public async Task<WorkingTreeStatus> StageAsync(string repo, IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        if (paths.Count == 0)
        {
            throw new GitOperationException("nothing_selected", "Select at least one file or folder to stage.");
        }

        var relative = paths.Select(p => GitRefs.NormalizeRelativePath(repo, p)).Distinct(StringComparer.Ordinal).ToList();

        foreach (var path in relative)
        {
            if (GitRefs.IsInsideNestedRepository(repo, path))
            {
                throw new GitOperationException(
                    "nested_repository",
                    $"'{path}' is a separate Git repository inside this workspace and cannot be staged.");
            }
        }

        await RequireResolvedAsync(repo, relative, ct).ConfigureAwait(false);
        var (stagePaths, _) = await ExpandRenamePathsAsync(repo, relative, ct).ConfigureAwait(false);

        if (stagePaths.Count > 0)
        {
            try
            {
                await GitRunner
                    .RunCheckedAsync(repo, ["add", "--", .. stagePaths], "stage_failed", literalPathspecs: true, ct: ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                _cache.Invalidate(repo);
            }
        }

        return await GetStatusAsync(repo, ct).ConfigureAwait(false);
    }

    /// <summary>Staging a conflicted file marks it as resolved, so it may not contain conflict markers any more.</summary>
    private async Task RequireResolvedAsync(string repo, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var status = await GetStatusAsync(repo, ct).ConfigureAwait(false);
        foreach (var file in status.Files.Where(f => f.Kind == FileChangeKind.Conflicted))
        {
            var chosen = paths.Any(p => p is "" or "." || file.Path == p || file.Path.StartsWith(p.TrimEnd('/') + "/", StringComparison.Ordinal));
            var full = Path.Combine(repo, file.Path);
            if (chosen && File.Exists(full) && File.ReadLines(full).Any(line => line.StartsWith("<<<<<<< ", StringComparison.Ordinal)))
            {
                throw new GitOperationException("unresolved", $"'{file.Path}' still has conflict markers. Resolve them before you stage it.");
            }
        }
    }

    /// <summary>Unstages explicit relative file or folder paths (<c>git restore --staged --</c>). Runs only on explicit user action (D26).</summary>
    public async Task<WorkingTreeStatus> UnstageAsync(string repo, IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        if (paths.Count == 0)
        {
            throw new GitOperationException("nothing_selected", "Select at least one file or folder to unstage.");
        }

        var status = await GetStatusAsync(repo, ct).ConfigureAwait(false);
        var relative = paths.Select(p => GitRefs.NormalizeRelativePath(repo, p)).Distinct(StringComparer.Ordinal).ToList();
        var unstagePaths = ExpandUnstageRenamePaths(repo, status, relative);

        try
        {
            if (status.HasCommits)
            {
                await GitRunner
                    .RunCheckedAsync(repo, ["restore", "--staged", "--", .. unstagePaths], "unstage_failed", literalPathspecs: true, ct: ct)
                    .ConfigureAwait(false);
            }
            else
            {
                await GitRunner
                    .RunCheckedAsync(repo, ["rm", "--cached", "-r", "--quiet", "--", .. unstagePaths], "unstage_failed", literalPathspecs: true, ct: ct)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            _cache.Invalidate(repo);
        }

        return await GetStatusAsync(repo, ct).ConfigureAwait(false);
    }

    /// <summary>Commits currently staged files. Repository hooks run (no --no-verify). Runs only on explicit user action (D26).</summary>
    public Task<CommitResult> CommitStagedAsync(string repo, string message, CancellationToken ct = default) =>
        CommitStagedAsync(repo, message, null, ct);

    internal async Task<CommitResult> CommitStagedAsync(string repo, string message, string? amendHead, CancellationToken ct)
    {
        RequireMessage(message);
        await RequireResolvedIndexAsync(repo, ct).ConfigureAwait(false);

        var status = await GetStatusAsync(repo, ct).ConfigureAwait(false);

        if (!status.Files.Any(f => f.Kind == FileChangeKind.Staged))
        {
            throw new GitOperationException("nothing_staged", "Stage at least one file before committing.");
        }

        return await CommitIndexAsync(repo, message, amendHead, ct).ConfigureAwait(false);
    }

    /// <summary>Stages every changed file except nested repositories, then commits. Repository hooks run (no --no-verify).</summary>
    public Task<CommitResult> CommitAllAsync(string repo, string message, CancellationToken ct = default) =>
        CommitAllAsync(repo, message, null, ct);

    internal async Task<CommitResult> CommitAllAsync(string repo, string message, string? amendHead, CancellationToken ct)
    {
        RequireMessage(message);
        await RequireResolvedIndexAsync(repo, ct).ConfigureAwait(false);

        var status = await GetStatusAsync(repo, ct).ConfigureAwait(false);

        if (status.Files.All(f => f.IsNestedRepository))
        {
            throw new GitOperationException("nothing_to_commit", "There are no changes to commit.");
        }

        var nested = status.Files
            .Where(f => f.IsNestedRepository)
            .Select(f => ":(exclude,literal)" + f.Path.TrimEnd('/'))
            .Distinct(StringComparer.Ordinal);

        // From here on the user's action finishes, even when the browser goes away.
        ct = CancellationToken.None;

        try
        {
            await GitRunner.RunCheckedAsync(repo, ["add", "--all", "--", ".", .. nested], "stage_failed", ct: ct).ConfigureAwait(false);
        }
        finally
        {
            _cache.Invalidate(repo);
        }

        return await CommitIndexAsync(repo, message, amendHead, ct).ConfigureAwait(false);
    }

    private static async Task RequireResolvedIndexAsync(string repo, CancellationToken ct)
    {
        var unmerged = await GitRunner.RunCheckedAsync(repo, ["diff", "--name-only", "--diff-filter=U", "-z", "--"],
            "index_check_failed", readOnly: true, ct: ct).ConfigureAwait(false);
        if (unmerged.Length > 0)
        {
            throw new GitOperationException("unresolved_conflicts", "Resolve and stage the conflicting files before committing.",
                string.Join("\n", unmerged.Split('\0', StringSplitOptions.RemoveEmptyEntries)));
        }
    }

    private static async Task RequireMarkerFreeAsync(string repo, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var result = await GitRunner.RunAsync(repo, ["diff", "--cached", "--check", "--", .. paths],
            literalPathspecs: true, readOnly: true, ct: ct).ConfigureAwait(false);
        if (result.Ok)
        {
            return;
        }

        var markers = result.Stdout.Split('\n').Select(line => line.TrimEnd('\r'))
            .Where(line => line.EndsWith(": leftover conflict marker", StringComparison.Ordinal)).ToArray();
        if (markers.Length > 0)
        {
            // Git also reports a lone "=======", which underlines a Markdown heading.
            var ends = await GitRunner.RunAsync(repo, ["grep", "--cached", "-I", "-n", "-E", "^(<<<<<<<|>>>>>>>)( |$)", "--", .. paths],
                literalPathspecs: true, readOnly: true, ct: ct).ConfigureAwait(false);
            var lines = ends.Stdout.Split('\n').ToArray();
            markers = [.. markers.Where(marker => lines.Any(line => line.StartsWith(marker[..^" leftover conflict marker".Length], StringComparison.Ordinal)))];
            if (ends.ExitCode is not (0 or 1))
            {
                throw new GitOperationException("index_check_failed", "Git could not inspect the staged changes.");
            }

            if (markers.Length == 0)
            {
                return;
            }

            throw new GitOperationException("conflict_markers", "Remove the new conflict markers and stage the resolved files.",
                string.Join("\n", markers));
        }

        // Git also reports ordinary whitespace diagnostics with exit code 2.
        if (result.ExitCode != 2 || result.Stdout.Length == 0)
        {
            throw new GitOperationException("index_check_failed", "Git could not inspect the staged changes.");
        }
    }

    private static void RequireMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            throw new GitOperationException("message_required", "Write a commit message.");
        }

        if (message.Length > 10_000)
        {
            throw new GitOperationException("message_too_long", "The commit message is too long.");
        }
    }

    private async Task<CommitResult> CommitIndexAsync(string repo, string message, string? amendHead, CancellationToken ct)
    {
        // From here on the user's action finishes, even when the browser goes away.
        ct = CancellationToken.None;

        try
        {
            if (amendHead is not null && (amendHead.Length == 0 ||
                await GitRefs.ResolveCommitAsync(repo, "HEAD", ct).ConfigureAwait(false) != amendHead))
            {
                throw new GitOperationException("preview_stale", "The last commit changed. Review it again before amending.");
            }

            await RequireMarkerFreeAsync(repo, [], ct).ConfigureAwait(false);
            var commit = await GitRunner
                .RunAsync(repo, ["commit", "--quiet", .. amendHead is null ? Array.Empty<string>() : ["--amend"], "--message", message.Trim()], GitRunner.HookTimeout, ct: ct)
                .ConfigureAwait(false);

            if (!commit.Ok)
            {
                var output = (commit.Stdout + "\n" + commit.Stderr).Trim();
                throw new GitOperationException("commit_failed", "The commit did not go through (a pre-commit hook may have failed).", output);
            }

            var sha = await GitRunner.RunCheckedAsync(repo, ["rev-parse", "HEAD"], "commit_failed", readOnly: true, ct: ct).ConfigureAwait(false);
            var summary = message.Trim().Split('\n')[0];
            return new CommitResult(sha.Trim(), summary, (commit.Stdout + commit.Stderr).Trim());
        }
        finally
        {
            _cache.Invalidate(repo);
        }
    }

    /// <summary>
    /// Generates a deterministic, concise commit message suggestion from staged changes (or current working tree changes
    /// when nothing is staged yet) plus optional ticket key/title. Never commits (D26).
    /// </summary>
    public async Task<CommitMessageSuggestion> GenerateCommitMessageAsync(
        string repo,
        string? ticketKey = null,
        string? ticketTitle = null,
        string? planSummary = null,
        CancellationToken ct = default)
    {
        var status = await GetStatusAsync(repo, ct).ConfigureAwait(false);
        var staged = status.Files.Where(f => f.Kind == FileChangeKind.Staged).ToList();
        var fromStaged = staged.Count > 0;
        var sourceFiles = fromStaged ? staged : status.Files.ToList();
        var uniquePaths = sourceFiles.Select(f => f.Path).Distinct(StringComparer.Ordinal).ToList();

        if (uniquePaths.Count == 0)
        {
            throw new GitOperationException("nothing_to_summarize", "There are no staged or modified files to summarize.");
        }

        var resolvedKey = string.IsNullOrWhiteSpace(ticketKey) ? null : ticketKey.Trim();
        var resolvedTitle = string.IsNullOrWhiteSpace(ticketTitle) ? null : ticketTitle.Trim();

        if (resolvedKey is null && !string.IsNullOrWhiteSpace(status.Branch))
        {
            var match = BranchTicketRegex().Match(status.Branch);

            if (match.Success)
            {
                resolvedKey = match.Groups[1].Value;

                if (resolvedTitle is null && match.Groups[2].Success)
                {
                    var slug = match.Groups[2].Value.Replace('-', ' ').Replace('_', ' ').Trim();

                    if (slug.Length > 0)
                    {
                        resolvedTitle = slug;
                    }
                }
            }
        }

        var prefix = InferCommitPrefix(resolvedTitle, sourceFiles, uniquePaths);
        var scope = resolvedKey is not null ? $"({resolvedKey})" : string.Empty;
        var subjectBody = resolvedTitle is not null
            ? FormatCommitSubject(resolvedTitle)
            : DescribeChangedPaths(sourceFiles, uniquePaths);
        var header = $"{prefix}{scope}: {subjectBody}";
        var body = string.IsNullOrWhiteSpace(planSummary) ? null : planSummary.Trim();
        var message = body is null ? header : header + "\n\n" + body;

        return new CommitMessageSuggestion(redactor.Redact(message), uniquePaths.Count, fromStaged);
    }

    /// <summary>
    /// Read-only pre-merge check between <paramref name="sourceBranch"/> and the current branch of <paramref name="repo"/>.
    /// Never modifies the index, refs, or working tree (D26). Refuses when the folder is not on <paramref name="expectedTarget"/>.
    /// </summary>
    public async Task<MergePreview> PreviewMergeAsync(string repo, string sourceBranch, string? expectedTarget = null, CancellationToken ct = default)
    {
        var source = await GitRefs.ValidateBranchNameAsync(repo, sourceBranch, ct).ConfigureAwait(false);
        var status = await GetStatusAsync(repo, ct).ConfigureAwait(false);

        if (status.Detached || status.Branch is null)
        {
            throw new GitOperationException("detached", "Check out a target branch before previewing a merge.");
        }

        RequireTarget(repo, status.Branch, expectedTarget);

        if (string.Equals(status.Branch, source, StringComparison.Ordinal))
        {
            throw new GitOperationException("same_branch", $"'{source}' is already the current branch.");
        }

        var branches = await ComputeBranchesAsync(repo, null, ct).ConfigureAwait(false);

        if (FindLocal(branches, source) is not { Sha: { } sourceSha } || status.HeadSha is null)
        {
            throw new GitOperationException("unknown_ref", $"Local branch '{source}' does not exist.");
        }

        return await CompareAsync(repo, status, source, sourceSha, ct).ConfigureAwait(false);
    }

    /// <summary>Compares <paramref name="sourceSha"/> with the checked-out branch. The token binds both names and both commits.</summary>
    internal async Task<MergePreview> CompareAsync(string repo, WorkingTreeStatus status, string source, string sourceSha, CancellationToken ct)
    {
        var targetRef = status.HeadSha ?? throw new GitOperationException("no_commits", "Create an initial commit.");
        if (status.Branch is null)
        {
            throw new GitOperationException("detached", "Check out a branch first.");
        }

        var sourceRef = sourceSha;
        var token = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', repo, source, sourceRef, status.Branch, targetRef))));
        var counts = await GitRunner
            .RunAsync(repo, ["rev-list", "--left-right", "--count", $"{targetRef}...{sourceRef}"], readOnly: true, ct: ct)
            .ConfigureAwait(false);
        var sides = counts.Stdout.Split((char[])['\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);

        if (!counts.Ok || sides.Length < 2 || !int.TryParse(sides[0], out var behindCommits) || !int.TryParse(sides[1], out var aheadCommits))
        {
            var detail = string.IsNullOrWhiteSpace(counts.Stderr) ? counts.Stdout.Trim() : counts.Stderr.Trim();
            throw new GitOperationException(
                "merge_preview_failed",
                $"Could not compare '{source}' against '{status.Branch}'.",
                string.IsNullOrWhiteSpace(detail) ? null : redactor.Redact(detail));
        }

        var targetDirty = !status.IsClean || PendingMergeHead(repo) is not null;

        if (aheadCommits == 0)
        {
            return new MergePreview(
                source,
                status.Branch,
                CanMerge: !targetDirty,
                HasConflicts: false,
                AlreadyUpToDate: true,
                TargetDirty: targetDirty,
                AheadCommits: 0,
                BehindCommits: behindCommits,
                ConflictingFiles: [])
            { SourceSha = sourceRef, TargetSha = targetRef, PreviewToken = token };
        }

        var mergeTree = await GitRunner
            .RunAsync(repo, ["merge-tree", "--write-tree", "--name-only", targetRef, sourceRef], readOnly: true, ct: ct)
            .ConfigureAwait(false);

        if (mergeTree.ExitCode == 0)
        {
            return new MergePreview(
                source,
                status.Branch,
                CanMerge: !targetDirty,
                HasConflicts: false,
                AlreadyUpToDate: false,
                TargetDirty: targetDirty,
                AheadCommits: aheadCommits,
                BehindCommits: behindCommits,
                ConflictingFiles: [])
            { SourceSha = sourceRef, TargetSha = targetRef, PreviewToken = token };
        }

        var rawOutput = (mergeTree.Stdout + "\n" + mergeTree.Stderr).Trim();
        var redactedDetail = string.IsNullOrWhiteSpace(rawOutput) ? null : redactor.Redact(rawOutput);

        if (mergeTree.ExitCode == 1)
        {
            var conflictingFiles = ParseMergeTreeConflicts(mergeTree.Stdout, mergeTree.Stderr);
            return new MergePreview(
                source,
                status.Branch,
                CanMerge: false,
                HasConflicts: true,
                AlreadyUpToDate: false,
                TargetDirty: targetDirty,
                AheadCommits: aheadCommits,
                BehindCommits: behindCommits,
                ConflictingFiles: conflictingFiles,
                Detail: redactedDetail)
            { SourceSha = sourceRef, TargetSha = targetRef, PreviewToken = token };
        }

        throw new GitOperationException(
            "merge_preview_failed",
            mergeTree.Message,
            redactedDetail);
    }

    public async Task<MergeResult> MergeReviewedAsync(string repo, string source, string? token, CancellationToken ct)
    {
        var preview = await PreviewMergeAsync(repo, source, ct: ct).ConfigureAwait(false);
        if (preview.TargetDirty)
        {
            throw new GitOperationException("dirty", "Commit or move the changes in the target checkout first.");
        }

        if (preview.HasConflicts)
        {
            throw new GitOperationException("merge_conflict", "Resolve the conflicting files first.", string.Join("\n", preview.ConflictingFiles));
        }

        if (!preview.CanMerge || token is null || token != preview.PreviewToken)
        {
            throw new GitOperationException("preview_stale", "Review the current source and target before merging.");
        }

        return await MergeAsync(repo, source, new MergeExpectation(preview.TargetBranch, preview.TargetSha, preview.SourceSha), ct).ConfigureAwait(false);
    }

    /// <summary>What the caller checked before a merge; anything else is refused.</summary>
    internal sealed record MergeExpectation(string Target, string? TargetSha = null, string? SourceSha = null, bool FastForwardOnly = false);

    /// <summary>
    /// Merges a local branch into the current branch of <paramref name="repo"/>. Refuses cleanly when the target working tree
    /// has tracked changes or when merge conflicts occur (automatically aborting conflicted merges so the tree stays clean, D26).
    /// </summary>
    public async Task<MergeResult> MergeAsync(string repo, string sourceBranch, MergeExpectation? expected = null, CancellationToken ct = default)
    {
        await RequireLocalMergeAsync(repo, ct).ConfigureAwait(false);
        var source = await GitRefs.ValidateBranchNameAsync(repo, sourceBranch, ct).ConfigureAwait(false);
        var status = await GetStatusAsync(repo, ct).ConfigureAwait(false);

        if (status.Detached || status.Branch is null)
        {
            throw new GitOperationException("detached", "Check out a target branch before merging.");
        }

        RequireTarget(repo, status.Branch, expected?.Target);

        if (!status.IsClean || PendingMergeHead(repo) is not null)
        {
            throw new GitOperationException("dirty", "Commit or discard tracked changes before merging.");
        }

        if (string.Equals(status.Branch, source, StringComparison.Ordinal))
        {
            throw new GitOperationException("same_branch", $"'{source}' is already the current branch.");
        }

        var branches = await ComputeBranchesAsync(repo, null, ct).ConfigureAwait(false);

        var tip = FindLocal(branches, source)?.Sha
            ?? throw new GitOperationException("unknown_ref", $"Local branch '{source}' does not exist.");

        if ((expected?.SourceSha is { } sourceSha && sourceSha != tip) || (expected?.TargetSha is { } targetSha && targetSha != status.HeadSha))
        {
            throw new GitOperationException("preview_stale", "The branches moved since the preview. Refresh and try again.");
        }

        // The commit, not the name: a tag may have the same name, and the branch may move in between.
        var into = status.Branch is "main" or "master" ? "" : $" into {status.Branch}";
        string[] args = expected?.FastForwardOnly == true
            ? ["merge", "--ff-only", tip]
            : ["merge", "--no-edit", "-m", $"Merge branch '{source}'{into}", tip];

        // From here on the user's action finishes, even when the browser goes away.
        ct = CancellationToken.None;
        await RefreshIndexAsync(repo, status, ct).ConfigureAwait(false);

        try
        {
            var merge = await GitRunner.RunAsync(repo, args, GitRunner.HookTimeout, ct: ct).ConfigureAwait(false);
            var output = (merge.Stdout + "\n" + merge.Stderr).Trim();

            if (!merge.Ok)
            {
                var mergeHead = await GitRunner
                    .RunAsync(repo, ["rev-parse", "--verify", "--quiet", "MERGE_HEAD"], readOnly: true, ct: ct)
                    .ConfigureAwait(false);
                var conflicted = mergeHead.Ok
                    || output.Contains("CONFLICT", StringComparison.OrdinalIgnoreCase)
                    || output.Contains("Automatic merge failed", StringComparison.OrdinalIgnoreCase);

                if (mergeHead.Ok)
                {
                    var aborted = await GitRunner.RunAsync(repo, ["merge", "--abort"], ct: ct).ConfigureAwait(false);
                    if (!aborted.Ok)
                    {
                        throw new GitOperationException("merge_pending", "Git left a pending merge. Open Git Changes to finish or abort it.",
                            redactor.Redact(aborted.Message));
                    }
                }

                if (conflicted)
                {
                    throw new GitOperationException(
                        "merge_conflict",
                        $"Merging '{source}' into '{status.Branch}' has conflicts. The merge was aborted so your working tree stays clean; resolve conflicts in your terminal.",
                        string.IsNullOrWhiteSpace(output) ? null : redactor.Redact(output));
                }

                throw new GitOperationException(
                    "merge_failed",
                    $"Could not merge '{source}' into '{status.Branch}'.",
                    string.IsNullOrWhiteSpace(output) ? null : redactor.Redact(output));
            }

            var sha = await GitRunner.RunCheckedAsync(repo, ["rev-parse", "HEAD"], "merge_failed", readOnly: true, ct: ct).ConfigureAwait(false);
            var alreadyUpToDate = output.Contains("Already up to date", StringComparison.OrdinalIgnoreCase);
            return new MergeResult(source, status.Branch, sha.Trim(), alreadyUpToDate, redactor.Redact(output));
        }
        finally
        {
            _cache.InvalidateRepository(repo);
        }
    }

    /// <summary>
    /// Safely deletes a local branch using <c>git branch -d</c> (never <c>-D</c>). Refuses if checked out in the
    /// main checkout or any linked worktree, or if the branch is not fully merged (D26).
    /// </summary>
    public async Task DeleteBranchAsync(string repo, string branchName, CancellationToken ct = default)
    {
        var name = await GitRefs.ValidateBranchNameAsync(repo, branchName, ct).ConfigureAwait(false);
        var status = await GetStatusAsync(repo, ct).ConfigureAwait(false);

        if (!status.Detached && string.Equals(status.Branch, name, StringComparison.Ordinal))
        {
            throw new GitOperationException("branch_checked_out", $"Branch '{name}' is currently checked out and cannot be deleted.");
        }

        var branches = await GetBranchesAsync(repo, ct).ConfigureAwait(false);
        var target = FindLocal(branches, name)
            ?? throw new GitOperationException("unknown_ref", $"Local branch '{name}' does not exist.");

        if (target.IsCurrent || target.WorktreePath is not null)
        {
            throw new GitOperationException("branch_checked_out", $"Branch '{name}' is checked out in a worktree and cannot be deleted.");
        }

        try
        {
            var result = await GitRunner.RunAsync(repo, ["branch", "-d", "--", name], ct: ct).ConfigureAwait(false);

            if (!result.Ok)
            {
                var output = (result.Stdout + "\n" + result.Stderr).Trim();
                var redacted = string.IsNullOrWhiteSpace(output) ? null : redactor.Redact(output);

                if (output.Contains("not fully merged", StringComparison.OrdinalIgnoreCase))
                {
                    throw new GitOperationException(
                        "branch_not_merged",
                        $"Branch '{name}' is not fully merged. Merge it before deleting.",
                        redacted);
                }

                if (output.Contains("used by worktree", StringComparison.OrdinalIgnoreCase)
                    || output.Contains("checked out at", StringComparison.OrdinalIgnoreCase))
                {
                    throw new GitOperationException(
                        "branch_checked_out",
                        $"Branch '{name}' is checked out in a worktree and cannot be deleted.",
                        redacted);
                }

                throw new GitOperationException(
                    "branch_delete_failed",
                    $"Could not delete branch '{name}'.",
                    redacted);
            }
        }
        finally
        {
            _cache.InvalidateRepository(repo);
        }
    }

    /// <summary>
    /// Syncs the current branch from <paramref name="baseBranch"/> using merge or rebase. Refuses dirty working trees
    /// (never auto-stashes) and automatically aborts conflicted merges or rebases so the tree stays clean (D26).
    /// </summary>
    public async Task<SyncResult> SyncFromBaseAsync(
        string repo,
        string? baseBranch,
        string? strategy,
        bool fetchFirst,
        CancellationToken ct = default)
    {
        var normalizedStrategy = string.IsNullOrWhiteSpace(strategy) ? "merge" : strategy.Trim().ToLowerInvariant();

        if (normalizedStrategy is not ("merge" or "rebase"))
        {
            throw new GitOperationException("invalid_strategy", "Sync strategy must be 'merge' or 'rebase'.");
        }

        var status = await GetStatusAsync(repo, ct).ConfigureAwait(false);

        if (status.Detached || status.Branch is null)
        {
            throw new GitOperationException("detached", "Check out a branch before syncing.");
        }

        if (status.HasTrackedChanges)
        {
            throw new GitOperationException("dirty", "Commit or discard tracked changes before syncing. KanbanShift never stashes for you.");
        }

        if (!status.HasCommits)
        {
            throw new GitOperationException("no_commits", "Make a first commit before syncing.");
        }

        var resolvedBase = string.IsNullOrWhiteSpace(baseBranch)
            ? await GitDiffService.DetectDefaultBaseAsync(repo, ct).ConfigureAwait(false)
            : baseBranch.Trim();

        if (resolvedBase.StartsWith('-') || resolvedBase.Length > 250)
        {
            throw new GitOperationException("invalid_ref", "Choose a valid base branch.");
        }

        if (string.Equals(resolvedBase, status.Branch, StringComparison.Ordinal))
        {
            throw new GitOperationException("same_branch", $"'{resolvedBase}' is already the current branch.");
        }

        GitResult? fetchResult = null;

        if (fetchFirst && status.HasRemote)
        {
            fetchResult = await GitRunner
                .RunAsync(repo, ["fetch", "--prune", "--quiet"], GitRunner.NetworkTimeout, ct: ct)
                .ConfigureAwait(false);
            _cache.InvalidateRepository(repo);
        }

        var baseExists = await GitRunner
            .RunAsync(repo, ["rev-parse", "--verify", "--quiet", "--end-of-options", resolvedBase + "^{commit}"], readOnly: true, ct: ct)
            .ConfigureAwait(false);

        if (!baseExists.Ok)
        {
            if (fetchResult is not null && !fetchResult.Ok)
            {
                var detail = string.IsNullOrWhiteSpace(fetchResult.Stderr) ? fetchResult.Stdout.Trim() : fetchResult.Stderr.Trim();
                throw new GitOperationException(
                    "fetch_failed",
                    fetchResult.Message,
                    string.IsNullOrWhiteSpace(detail) ? null : redactor.Redact(detail));
            }

            throw new GitOperationException("unknown_ref", $"Base branch '{resolvedBase}' does not exist in this repository.");
        }

        var behindRes = await GitRunner
            .RunCheckedAsync(repo, ["rev-list", "--count", $"HEAD..{resolvedBase}"], "sync_failed", readOnly: true, ct: ct)
            .ConfigureAwait(false);

        if (!int.TryParse(behindRes.Trim(), out var behindCount))
        {
            throw new GitOperationException("sync_failed", $"Could not determine commits behind '{resolvedBase}'.");
        }

        if (behindCount == 0)
        {
            var headSha = status.HeadSha
                ?? (await GitRunner.RunCheckedAsync(repo, ["rev-parse", "HEAD"], "sync_failed", readOnly: true, ct: ct).ConfigureAwait(false)).Trim();
            return new SyncResult(status.Branch, resolvedBase, normalizedStrategy, headSha, AlreadyUpToDate: true, Output: string.Empty);
        }

        // From here on the user's action finishes, even when the browser goes away.
        ct = CancellationToken.None;
        await RefreshIndexAsync(repo, status, ct).ConfigureAwait(false);

        try
        {
            string[] syncArgs = normalizedStrategy == "rebase"
                ? ["rebase", resolvedBase]
                : ["merge", "--no-edit", resolvedBase];
            var sync = await GitRunner.RunAsync(repo, syncArgs, GitRunner.HookTimeout, ct: ct).ConfigureAwait(false);
            var output = (sync.Stdout + "\n" + sync.Stderr).Trim();

            if (!sync.Ok)
            {
                var conflicted = false;

                if (normalizedStrategy == "merge")
                {
                    var mergeHead = await GitRunner
                        .RunAsync(repo, ["rev-parse", "--verify", "--quiet", "MERGE_HEAD"], readOnly: true, ct: ct)
                        .ConfigureAwait(false);
                    conflicted = mergeHead.Ok
                        || output.Contains("CONFLICT", StringComparison.OrdinalIgnoreCase)
                        || output.Contains("Automatic merge failed", StringComparison.OrdinalIgnoreCase);

                    if (mergeHead.Ok)
                    {
                        _ = await GitRunner.RunAsync(repo, ["merge", "--abort"], ct: ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    var rebaseInProgress = await IsRebaseInProgressAsync(repo, ct).ConfigureAwait(false);
                    conflicted = rebaseInProgress
                        || output.Contains("CONFLICT", StringComparison.OrdinalIgnoreCase)
                        || output.Contains("could not apply", StringComparison.OrdinalIgnoreCase);

                    if (rebaseInProgress)
                    {
                        _ = await GitRunner.RunAsync(repo, ["rebase", "--abort"], ct: ct).ConfigureAwait(false);
                    }
                }

                var redactedOutput = string.IsNullOrWhiteSpace(output) ? null : redactor.Redact(output);

                if (conflicted)
                {
                    throw new GitOperationException(
                        "sync_conflict",
                        $"Syncing '{status.Branch}' with '{resolvedBase}' via {normalizedStrategy} has conflicts. The {normalizedStrategy} was aborted so your working tree stays clean; resolve conflicts in your terminal.",
                        redactedOutput);
                }

                throw new GitOperationException(
                    "sync_failed",
                    $"Could not sync '{status.Branch}' with '{resolvedBase}' via {normalizedStrategy}.",
                    redactedOutput);
            }

            var newHeadSha = (await GitRunner.RunCheckedAsync(repo, ["rev-parse", "HEAD"], "sync_failed", readOnly: true, ct: ct).ConfigureAwait(false)).Trim();
            return new SyncResult(status.Branch, resolvedBase, normalizedStrategy, newHeadSha, AlreadyUpToDate: false, Output: redactor.Redact(output));
        }
        finally
        {
            _cache.InvalidateRepository(repo);
        }
    }

    /// <summary>Lists recent commits on HEAD (or <c>baseRef..HEAD</c> when <paramref name="baseRef"/> resolves to a commit).</summary>
    public async Task<IReadOnlyList<CommitInfo>> ListCommitsAsync(
        string repo,
        int limit = 15,
        string? baseRef = null,
        CancellationToken ct = default)
    {
        var clampedLimit = Math.Clamp(limit, 1, 50);
        var status = await GetStatusAsync(repo, ct).ConfigureAwait(false);

        if (!status.HasCommits)
        {
            return [];
        }

        var range = "HEAD";

        if (!string.IsNullOrWhiteSpace(baseRef))
        {
            var trimmedBase = baseRef.Trim();

            if (!trimmedBase.StartsWith('-') && trimmedBase.Length <= 250)
            {
                var baseExists = await GitRunner
                    .RunAsync(repo, ["rev-parse", "--verify", "--quiet", "--end-of-options", trimmedBase + "^{commit}"], readOnly: true, ct: ct)
                    .ConfigureAwait(false);

                if (baseExists.Ok)
                {
                    range = $"{trimmedBase}..HEAD";
                }
            }
        }

        var output = await GitRunner
            .RunCheckedAsync(repo, ["log", $"-n{clampedLimit}", "--format=%H%x00%h%x00%s%x00%an%x00%ct%x00%P", range], "commits_failed", readOnly: true, ct: ct)
            .ConfigureAwait(false);

        var commits = new List<CommitInfo>();

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.TrimEnd('\r').Split('\0');

            if (fields.Length < 6)
            {
                continue;
            }

            var committedAt = long.TryParse(fields[4], out var unixSeconds) ? unixSeconds * 1000 : 0;
            var isMerge = fields[5].Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 1;
            commits.Add(new CommitInfo(fields[0], fields[1], fields[2], fields[3], committedAt, isMerge));
        }

        return commits;
    }

    /// <summary>
    /// Creates a non-destructive revert commit for <paramref name="sha"/> (<c>git revert --no-edit</c>; never <c>git reset --hard</c>).
    /// Refuses detached HEAD, dirty working trees, and merge commits; auto-aborts conflicted reverts so the working tree stays clean (D26).
    /// </summary>
    public async Task<RevertResult> RevertCommitAsync(string repo, string sha, CancellationToken ct = default)
    {
        var trimmedSha = sha?.Trim() ?? string.Empty;

        if (!CommitShaRegex().IsMatch(trimmedSha))
        {
            throw new GitOperationException("invalid_ref", "Provide a valid commit SHA (7 to 40 hexadecimal characters).");
        }

        var status = await GetStatusAsync(repo, ct).ConfigureAwait(false);

        if (status.Detached || status.Branch is null)
        {
            throw new GitOperationException("detached", "Check out a branch before reverting a commit.");
        }

        if (status.HasTrackedChanges)
        {
            throw new GitOperationException("dirty", "Commit or discard tracked changes before reverting a commit.");
        }

        var resolved = await GitRunner
            .RunAsync(repo, ["rev-parse", "--verify", "--quiet", trimmedSha + "^{commit}"], readOnly: true, ct: ct)
            .ConfigureAwait(false);

        if (!resolved.Ok || string.IsNullOrWhiteSpace(resolved.Stdout))
        {
            throw new GitOperationException("unknown_ref", $"Commit '{trimmedSha}' does not exist in this repository.");
        }

        var fullSha = resolved.Stdout.Trim();
        var parentsRes = await GitRunner
            .RunCheckedAsync(repo, ["rev-list", "--parents", "-n", "1", fullSha], "revert_failed", readOnly: true, ct: ct)
            .ConfigureAwait(false);
        var parentTokens = parentsRes.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);

        if (parentTokens.Length > 2)
        {
            throw new GitOperationException(
                "merge_commit_unsupported",
                "Reverting merge commits automatically is not supported; revert it in your terminal with git revert -m 1.");
        }

        // From here on the user's action finishes, even when the browser goes away.
        ct = CancellationToken.None;
        await RefreshIndexAsync(repo, status, ct).ConfigureAwait(false);

        try
        {
            var revert = await GitRunner
                .RunAsync(repo, ["revert", "--no-edit", fullSha], GitRunner.HookTimeout, ct: ct)
                .ConfigureAwait(false);
            var output = (revert.Stdout + "\n" + revert.Stderr).Trim();

            if (!revert.Ok)
            {
                var revertHead = await GitRunner
                    .RunAsync(repo, ["rev-parse", "--verify", "--quiet", "REVERT_HEAD"], readOnly: true, ct: ct)
                    .ConfigureAwait(false);
                var isEmpty = output.Contains("nothing to commit", StringComparison.OrdinalIgnoreCase)
                    || output.Contains("previous cherry-pick is now empty", StringComparison.OrdinalIgnoreCase);
                var conflicted = !isEmpty
                    && (revertHead.Ok
                        || output.Contains("CONFLICT", StringComparison.OrdinalIgnoreCase)
                        || output.Contains("could not revert", StringComparison.OrdinalIgnoreCase));

                if (revertHead.Ok)
                {
                    _ = await GitRunner.RunAsync(repo, ["revert", "--abort"], ct: ct).ConfigureAwait(false);
                }

                var redactedOutput = string.IsNullOrWhiteSpace(output) ? null : redactor.Redact(output);

                if (conflicted)
                {
                    throw new GitOperationException(
                        "revert_conflict",
                        $"Reverting commit '{fullSha[..7]}' has conflicts. The revert was aborted so your working tree stays clean; resolve it in your terminal.",
                        redactedOutput);
                }

                throw new GitOperationException(
                    "revert_failed",
                    $"Could not revert commit '{fullSha[..7]}'.",
                    redactedOutput);
            }

            var newHeadSha = (await GitRunner.RunCheckedAsync(repo, ["rev-parse", "HEAD"], "revert_failed", readOnly: true, ct: ct).ConfigureAwait(false)).Trim();
            var subject = (await GitRunner.RunCheckedAsync(repo, ["log", "-1", "--format=%s", "HEAD"], "revert_failed", readOnly: true, ct: ct).ConfigureAwait(false)).Trim();
            return new RevertResult(fullSha, newHeadSha, subject, redactor.Redact(output));
        }
        finally
        {
            _cache.InvalidateRepository(repo);
        }
    }

    private static async Task<bool> IsRebaseInProgressAsync(string repo, CancellationToken ct)
    {
        foreach (var marker in new[] { "rebase-merge", "rebase-apply" })
        {
            var res = await GitRunner
                .RunAsync(repo, ["rev-parse", "--git-path", marker], readOnly: true, ct: ct)
                .ConfigureAwait(false);

            if (!res.Ok)
            {
                continue;
            }

            var rawPath = res.Stdout.Trim();

            if (rawPath.Length == 0)
            {
                continue;
            }

            var fullPath = Path.IsPathRooted(rawPath) ? rawPath : Path.Combine(repo, rawPath);

            if (Directory.Exists(fullPath) || File.Exists(fullPath))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<string> ParseMergeTreeConflicts(string stdout, string stderr)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        var lines = stdout.Split('\n');

        if (lines.Length > 1)
        {
            var firstLine = lines[0].Trim();
            var startIndex = IsHexOid(firstLine) ? 1 : 0;

            for (var i = startIndex; i < lines.Length; i++)
            {
                var line = lines[i].TrimEnd('\r');

                if (string.IsNullOrWhiteSpace(line))
                {
                    break;
                }

                if (line.StartsWith("CONFLICT ", StringComparison.Ordinal) || line.StartsWith("Auto-merging ", StringComparison.Ordinal))
                {
                    break;
                }

                files.Add(line.Trim());
            }
        }

        if (files.Count == 0)
        {
            foreach (var source in new[] { stdout, stderr })
            {
                foreach (var raw in source.Split('\n'))
                {
                    var line = raw.TrimEnd('\r').Trim();
                    var match = MergeConflictLineRegex().Match(line);

                    if (match.Success)
                    {
                        var path = match.Groups[1].Value.Trim();

                        if (path.Length > 0)
                        {
                            files.Add(path);
                        }
                    }
                }
            }
        }

        return [.. files.OrderBy(f => f, StringComparer.Ordinal)];
    }

    internal static bool IsHexOid(string value)
    {
        if (value.Length is not (40 or 64))
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static List<string> ExpandUnstageRenamePaths(string repo, WorkingTreeStatus status, List<string> relative)
    {
        var selectedSet = new HashSet<string>(relative, StringComparer.Ordinal);
        var result = new List<string>(relative);
        var seen = new HashSet<string>(relative, StringComparer.Ordinal);

        foreach (var file in status.Files)
        {
            if (file.Kind != FileChangeKind.Staged || file.OriginalPath is null || file.IndexStatus != 'R')
            {
                continue;
            }

            var current = GitRefs.NormalizeRelativePath(repo, file.Path);
            var original = GitRefs.NormalizeRelativePath(repo, file.OriginalPath);

            if (selectedSet.Contains(current) && seen.Add(original))
            {
                result.Add(original);
            }
        }

        return result;
    }

    private static string InferCommitPrefix(string? title, List<FileChange> files, List<string> uniquePaths)
    {
        if (!string.IsNullOrWhiteSpace(title))
        {
            var lower = title.ToLowerInvariant();

            if (lower.StartsWith("fix", StringComparison.Ordinal)
                || lower.Contains("bug", StringComparison.Ordinal)
                || lower.Contains("crash", StringComparison.Ordinal)
                || lower.Contains("timeout", StringComparison.Ordinal)
                || lower.Contains("broken", StringComparison.Ordinal)
                || lower.Contains("drops ", StringComparison.Ordinal))
            {
                return "fix";
            }

            if (lower.StartsWith("refactor", StringComparison.Ordinal))
            {
                return "refactor";
            }

            if (lower.StartsWith("doc", StringComparison.Ordinal))
            {
                return "docs";
            }

            if (lower.StartsWith("test", StringComparison.Ordinal))
            {
                return "test";
            }
        }

        if (uniquePaths.All(IsTestPath))
        {
            return "test";
        }

        if (uniquePaths.All(IsDocPath))
        {
            return "docs";
        }

        if (!string.IsNullOrWhiteSpace(title) || files.Any(f => f.Kind == FileChangeKind.Untracked || f.IndexStatus == 'A'))
        {
            return "feat";
        }

        return "chore";
    }

    private static bool IsTestPath(string path)
    {
        var lower = path.ToLowerInvariant();
        return lower.StartsWith("tests/", StringComparison.Ordinal)
            || lower.Contains(".test.", StringComparison.Ordinal)
            || lower.Contains(".spec.", StringComparison.Ordinal)
            || lower.EndsWith("tests.cs", StringComparison.Ordinal)
            || lower.EndsWith("test.cs", StringComparison.Ordinal);
    }

    private static bool IsDocPath(string path)
    {
        var lower = path.ToLowerInvariant();
        return lower.StartsWith("docs/", StringComparison.Ordinal)
            || lower.EndsWith(".md", StringComparison.Ordinal)
            || lower.EndsWith(".txt", StringComparison.Ordinal);
    }

    private static string FormatCommitSubject(string title)
    {
        var cleaned = title.Replace('\r', ' ').Replace('\n', ' ').Trim();

        if (cleaned.Length == 0)
        {
            return "update workspace changes";
        }

        if (cleaned.Length > 1 && char.IsUpper(cleaned[0]) && char.IsLower(cleaned[1]))
        {
            cleaned = char.ToLowerInvariant(cleaned[0]) + cleaned[1..];
        }

        return cleaned.Length > 72 ? cleaned[..72].TrimEnd() : cleaned;
    }

    private static string DescribeChangedPaths(List<FileChange> files, List<string> uniquePaths)
    {
        var allAdded = files.All(f => f.Kind == FileChangeKind.Untracked || f.IndexStatus == 'A');
        var allDeleted = files.All(f => f.IndexStatus == 'D' || f.WorktreeStatus == 'D');
        var verb = allAdded ? "add" : allDeleted ? "remove" : "update";
        var names = uniquePaths.Select(Path.GetFileName).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal).ToList();

        if (names.Count == 1)
        {
            return $"{verb} {names[0]}";
        }

        if (names.Count == 2)
        {
            return $"{verb} {names[0]} and {names[1]}";
        }

        var remaining = uniquePaths.Count - 1;
        return $"{verb} {names[0]} and {remaining} other files";
    }

    [GeneratedRegex(@"^([A-Z][A-Z0-9]+-\d+)(?:[-/_](.+))?$")]
    private static partial Regex BranchTicketRegex();

    [GeneratedRegex(@"^[0-9a-fA-F]{7,40}$")]
    private static partial Regex CommitShaRegex();

    [GeneratedRegex(@"^CONFLICT\s*\([^)]*\):\s*Merge conflict in\s+(.+)$")]
    private static partial Regex MergeConflictLineRegex();

    /// <summary>
    /// Expands any selected rename destination path to also include its deleted source path so path-limited commits record
    /// the complete rename instead of leaving a staged deletion behind.
    /// </summary>
    private async Task<(List<string> StagePaths, List<string> CommitPaths)> ExpandRenamePathsAsync(
        string repo, List<string> relative, CancellationToken ct)
    {
        var status = await GetStatusAsync(repo, ct).ConfigureAwait(false);
        var selectedSet = new HashSet<string>(relative, StringComparer.Ordinal);
        var commitPaths = new List<string>(relative);
        var commitSet = new HashSet<string>(relative, StringComparer.Ordinal);
        var alreadyRemovedFromIndex = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in status.Files)
        {
            if (file.IndexStatus == 'D' && file.WorktreeStatus == '.')
            {
                alreadyRemovedFromIndex.Add(GitRefs.NormalizeRelativePath(repo, file.Path));
            }

            if (file.OriginalPath is null || (file.IndexStatus != 'R' && file.WorktreeStatus != 'R'))
            {
                continue;
            }

            var current = GitRefs.NormalizeRelativePath(repo, file.Path);
            var original = GitRefs.NormalizeRelativePath(repo, file.OriginalPath);
            if (file.IndexStatus == 'R')
            {
                alreadyRemovedFromIndex.Add(original);
            }

            if (selectedSet.Contains(current) && commitSet.Add(original))
            {
                commitPaths.Add(original);
            }
        }

        var stagePaths = new List<string>(commitPaths.Count);
        foreach (var path in commitPaths)
        {
            // A path already removed from the index (staged rename source or `git rm`) and absent from disk fails `git add --all`.
            var fullPath = Path.Combine(repo, path.Replace('/', Path.DirectorySeparatorChar));
            if (alreadyRemovedFromIndex.Contains(path) && (!selectedSet.Contains(path) || !File.Exists(fullPath)))
            {
                continue;
            }

            stagePaths.Add(path);
        }

        return (stagePaths, commitPaths);
    }

    private async Task<(string Remote, string? UpstreamRemote)> ResolveRemoteAsync(
        string repo, WorkingTreeStatus status, string? remoteOverride, CancellationToken ct)
    {
        var remotes = await GetRemotesAsync(repo, ct).ConfigureAwait(false);

        if (remotes.Count == 0)
        {
            throw new GitOperationException("no_remote", "This repository has no remote. Add one with `git remote add origin <url>`.");
        }

        var upstreamRemote = FindUpstreamRemote(status.Upstream, remotes);

        if (remoteOverride is not null)
        {
            return remotes.Contains(remoteOverride, StringComparer.Ordinal)
                ? (remoteOverride, upstreamRemote)
                : throw new GitOperationException("unknown_remote", $"Remote '{remoteOverride}' does not exist.");
        }

        if (upstreamRemote is not null)
        {
            return (upstreamRemote, upstreamRemote);
        }

        return (DefaultRemote(remotes)!, null);
    }

    private static string? DefaultRemote(IReadOnlyList<string> remotes) =>
        remotes.Contains("origin", StringComparer.Ordinal) ? "origin" : remotes.Count == 0 ? null : remotes[0];

    private static async Task<(string RemoteBranch, string RemoteRef)> ResolveUpstreamTargetAsync(
        string repo, string localBranch, string remote, CancellationToken ct)
    {
        // It also names an upstream that is gone. "rev-parse @{upstream}" does not.
        var upstream = await GitRunner
            .RunAsync(repo, ["for-each-ref", "--format=%(upstream)", $"refs/heads/{localBranch}"], readOnly: true, ct: ct)
            .ConfigureAwait(false);
        var expectedPrefix = $"refs/remotes/{remote}/";
        var trackingRef = upstream.Ok ? upstream.Stdout.Trim() : string.Empty;
        if (!trackingRef.StartsWith(expectedPrefix, StringComparison.Ordinal))
        {
            throw new GitOperationException(
                "invalid_upstream",
                "Could not resolve the upstream branch for this checkout. Check the branch tracking configuration.");
        }

        var trackingBranch = trackingRef[expectedPrefix.Length..];
        var mergeCfg = await GitRunner
            .RunAsync(repo, ["config", "--get", $"branch.{localBranch}.merge"], readOnly: true, ct: ct)
            .ConfigureAwait(false);
        var mergeRef = mergeCfg.Ok ? mergeCfg.Stdout.Trim() : string.Empty;
        var remoteBranch = mergeRef.StartsWith("refs/heads/", StringComparison.Ordinal)
            ? mergeRef["refs/heads/".Length..]
            : trackingBranch;
        if (string.IsNullOrWhiteSpace(remoteBranch) || remoteBranch.StartsWith('-'))
        {
            throw new GitOperationException(
                "invalid_upstream",
                "Could not resolve the upstream branch for this checkout. Check the branch tracking configuration.");
        }

        return (remoteBranch, trackingRef);
    }

    private static string ComputePreviewToken(
        string headSha,
        string remote,
        string targetRef,
        string[] rangeArgs,
        int commitsToPush,
        bool secretScanFailed,
        IReadOnlyList<string> secretWarnings)
    {
        var payload = JsonSerializer.Serialize(new
        {
            headSha,
            remote,
            targetRef,
            rangeArgs,
            commitsToPush,
            secretScanFailed,
            secretWarnings,
        });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    private static string? FindUpstreamRemote(string? upstream, IReadOnlyList<string> remotes)
    {
        if (upstream is null)
        {
            return null;
        }

        string? matched = null;
        foreach (var candidate in remotes)
        {
            if (upstream.StartsWith(candidate + "/", StringComparison.Ordinal)
                && (matched is null || candidate.Length > matched.Length))
            {
                matched = candidate;
            }
        }

        return matched;
    }

    /// <summary>Quick scan of added lines in outgoing commits with the app's secret patterns.</summary>
    private async Task<(IReadOnlyList<string> Warnings, bool Failed)> ScanOutgoingForSecretsAsync(string repo, string[] rangeArgs, CancellationToken ct)
    {
        string[] args = ["log", "--patch", "--no-color", "--no-ext-diff", "--no-textconv", "--format=", .. rangeArgs];

        var result = await GitRunner.RunAsync(repo, args, readOnly: true, ct: ct).ConfigureAwait(false);

        if (!result.Ok)
        {
            var detail = string.IsNullOrWhiteSpace(result.Stderr) ? result.Message : result.Stderr.Trim();
            return ([$"Could not scan outgoing commits for secrets: {redactor.Redact(detail)}"], true);
        }

        var warnings = new List<string>();
        string? file = null;

        foreach (var line in result.Stdout.Split('\n'))
        {
            if (line.StartsWith("+++ b/", StringComparison.Ordinal))
            {
                file = line[6..].TrimEnd('\r');
                continue;
            }

            if (!line.StartsWith('+') || line.StartsWith("+++", StringComparison.Ordinal))
            {
                continue;
            }

            if (redactor.Redact(line) != line)
            {
                warnings.Add($"{file ?? "?"}: {redactor.Redact(line.TrimEnd('\r'))[1..].Trim()}");

                if (warnings.Count >= MaxSecretWarnings)
                {
                    break;
                }
            }
        }

        return (warnings, false);
    }

    /// <summary>Remote names, cached until the repository's config file changes.</summary>
    private async Task<IReadOnlyList<string>> GetRemotesAsync(string repo, CancellationToken ct)
    {
        if (_cache.TryGetRemotes(repo, out var cached))
        {
            return cached;
        }

        var generation = _cache.GetGeneration(repo);
        return await _cache.CoalesceAsync<IReadOnlyList<string>>(repo, "meta:remotes", async innerCt =>
        {
            var output = await GitRunner.RunAsync(repo, ["remote"], readOnly: true, ct: innerCt).ConfigureAwait(false);

            if (!output.Ok)
            {
                return [];
            }

            var remotes = output.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            _cache.SetRemotes(repo, generation, remotes);
            return remotes;
        }, ct).ConfigureAwait(false);
    }

    private async Task<long?> GetLastFetchTimeAsync(string repo, CancellationToken ct)
    {
        if (_cache.TryGetLastFetchedAt(repo, out var cached))
        {
            return cached;
        }

        var commonDir = await GitRunner
            .RunAsync(repo, ["rev-parse", "--path-format=absolute", "--git-common-dir"], readOnly: true, ct: ct)
            .ConfigureAwait(false);

        if (!commonDir.Ok)
        {
            return null;
        }

        var trimmed = commonDir.Stdout.Trim();
        _cache.SetGitCommonDir(repo, trimmed);
        var fetchHead = new FileInfo(Path.Combine(trimmed, "FETCH_HEAD"));
        return fetchHead.Exists ? new DateTimeOffset(fetchHead.LastWriteTimeUtc).ToUnixTimeMilliseconds() : null;
    }

    private static (int Ahead, int Behind, bool Gone) ParseTrack(string track)
    {
        if (track == "gone")
        {
            return (0, 0, true);
        }

        var ahead = 0;
        var behind = 0;

        foreach (var part in track.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith("ahead ", StringComparison.Ordinal))
            {
                _ = int.TryParse(part[6..], out ahead);
            }
            else if (part.StartsWith("behind ", StringComparison.Ordinal))
            {
                _ = int.TryParse(part[7..], out behind);
            }
        }

        return (ahead, behind, false);
    }
}
