using System.Text.RegularExpressions;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;

namespace KanbanShift.Modules.Git;

internal sealed partial class GitService
{
    internal static async Task<bool> LocalMergeEnabledAsync(string path, CancellationToken ct)
    {
        var setting = await GitRunner.RunAsync(path, ["config", "--local", "--bool", "--get", "kanbanshift.allowLocalMerge"],
            readOnly: true, ct: ct).ConfigureAwait(false);
        return setting.ExitCode == 1 || (setting.Ok && setting.Stdout.Trim() == "true");
    }

    internal async Task PrepareConflictsAsync(string path, string sha, CancellationToken ct)
    {
        var existing = await GitRunner.RunAsync(path, ["rev-parse", "--verify", "--quiet", "MERGE_HEAD"], readOnly: true, ct: ct).ConfigureAwait(false);
        if (existing.Ok)
        {
            throw new GitOperationException("merge_active", "Finish the current merge first.");
        }

        try
        {
            var result = await GitRunner.RunAsync(path, ["merge", "--no-autostash", "--no-ff", "--no-commit", sha],
                GitRunner.HookTimeout, ct: ct).ConfigureAwait(false);
            var pending = await GitRunner.RunAsync(path, ["rev-parse", "--verify", "--quiet", "MERGE_HEAD"], readOnly: true, ct: ct).ConfigureAwait(false);
            if (result.ExitCode != 1 || !pending.Ok || pending.Stdout.Trim() != sha)
            {
                throw new GitOperationException("merge_changed", "Check Git status. If a merge is pending, review it or use git merge --abort.");
            }
        }
        finally
        {
            _cache.InvalidateRepository(path);
        }
    }

    private static async Task RequireLocalMergeAsync(string path, CancellationToken ct)
    {
        if (!await LocalMergeEnabledAsync(path, ct).ConfigureAwait(false))
        {
            throw new GitOperationException("merge_disabled", "Local branch merges are disabled for this repository.");
        }
    }
}

internal sealed partial class CheckoutService
{
    internal sealed record Comparison(MergePreview Preview, string SourceSha, string Token, bool Remote, bool Enabled);

    private async Task<Comparison> CompareAsync(ProjectDto p, GitCheckout t, CheckoutRequest body, CancellationToken ct)
    {
        var status = await git.GetStatusAsync(t.Path, ct).ConfigureAwait(false);
        if (status.HeadSha is null || status.HeadSha != t.HeadSha || status.Branch != t.Branch || t.Branch is null)
        {
            throw new GitOperationException("preview_stale", "Refresh this checkout first.");
        }

        var branches = await git.GetBranchesAsync(t.Path, p.DefaultBaseBranch, ct).ConfigureAwait(false);
        var remote = body.Scope == "base";
        var upstream = remote ? GitService.FindBase(branches)?.Remote : null;
        var local = remote ? null : GitService.FindLocal(branches, body.Branch);
        var source = upstream?.Name ?? body.Branch;
        var sha = upstream?.Sha ?? local?.Sha;
        if (source is null || sha is null || source == t.Branch)
        {
            throw new GitOperationException("unknown_ref", "Choose another local branch or fetch the tracked base.");
        }

        var preview = await git.CompareAsync(t.Path, status, source, sha, ct).ConfigureAwait(false);
        var enabled = await GitService.LocalMergeEnabledAsync(t.Path, ct).ConfigureAwait(false);
        return new Comparison(preview, sha, Digest($"{t.Id}:{status.HeadSha}:{sha}:{source}"), remote, enabled);
    }

    [GeneratedRegex(@"^(?:https://github\.com/|git@github\.com:|ssh://git@github\.com/)([A-Za-z0-9-]+/[A-Za-z0-9_.-]+?)(?:\.git)?/?$")]
    private static partial Regex GitHubUrl();

    internal static string RepositoryName(string url)
    {
        var match = GitHubUrl().Match(url.Trim());
        if (!match.Success || match.Groups[1].Value.Split('/')[1] is "." or "..")
        {
            throw new GitOperationException("unsupported_remote", "Use a GitHub.com HTTPS or SSH remote without embedded credentials.");
        }

        return match.Groups[1].Value;
    }

    private async Task<object> PullRequestAsync(ProjectDto p, GitCheckout t, CheckoutRequest body, bool create, CancellationToken ct)
    {
        var branches = await git.GetBranchesAsync(t.Path, p.DefaultBaseBranch, ct).ConfigureAwait(false);
        var branch = GitService.FindLocal(branches, t.Branch);
        var head = branches.Remote.FirstOrDefault(r => r.Name == branch?.Upstream);
        var target = GitService.FindBase(branches)?.Remote;
        if (branch is null || head is null || target is null || head.Remote != target.Remote || head.Ref == target.Ref ||
            branch.Sha != head.Sha || t.HeadSha != branch.Sha || t.Locked is not null ||
            !(await git.GetStatusAsync(t.Path, ct).ConfigureAwait(false)).IsClean)
        {
            throw new GitOperationException("pr_unavailable", "Use a clean, published branch synced with its upstream. Track the base on the same remote.");
        }

        var url = await GitRunner.RunCheckedAsync(t.Path, ["remote", "get-url", "--", head.Remote], "remote_missing",
            readOnly: true, ct: ct).ConfigureAwait(false);
        var repository = RepositoryName(url);
        var token = Digest($"{t.Id}:{repository}:{head.Ref}:{head.Sha}:{target.Ref}:{target.Sha}");
        if (!create)
        {
            return new { repository, head = head.ShortName, target = target.ShortName, token };
        }

        CheckToken(body.Token, token);
        if (string.IsNullOrWhiteSpace(body.Message) || body.Message.Length > 256 || body.Content?.Length > 8000)
        {
            throw new GitOperationException("pr_invalid", "Enter a title up to 256 characters and a description up to 8000 characters.");
        }

        var tips = await GitRunner.RunCheckedAsync(t.Path, ["ls-remote", "--heads", "--", head.Remote,
            "refs/heads/" + head.ShortName, "refs/heads/" + target.ShortName], "fetch_failed", GitRunner.NetworkTimeout,
            readOnly: true, ct: ct).ConfigureAwait(false);
        var lines = tips.Split('\n', StringSplitOptions.TrimEntries);
        if (!lines.Contains($"{head.Sha}\trefs/heads/{head.ShortName}") || !lines.Contains($"{target.Sha}\trefs/heads/{target.ShortName}"))
        {
            throw new GitOperationException("preview_stale", "Remote branches changed. Fetch and review again.");
        }

        var result = await GitRunner.RunAsync(t.Path, ["api", "--hostname", "github.com", "--method", "POST",
            $"repos/{repository}/pulls", "-f", "head=" + head.ShortName, "-f", "base=" + target.ShortName,
            "-f", "title=" + body.Message.Trim(), "-f", "body=" + body.Content, "--jq", ".html_url"],
            GitRunner.NetworkTimeout, ct: ct, github: true).ConfigureAwait(false);
        var link = result.Stdout.Trim();
        if (!result.Ok || !link.StartsWith($"https://github.com/{repository}/pull/", StringComparison.OrdinalIgnoreCase))
        {
            throw new GitOperationException("pr_failed", "Check GitHub for an existing PR, permissions and gh auth status before retrying.");
        }

        return new { url = link };
    }
}
