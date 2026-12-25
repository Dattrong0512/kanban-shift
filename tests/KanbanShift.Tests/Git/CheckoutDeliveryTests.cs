using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Git;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;

namespace KanbanShift.Tests;

public class CheckoutDeliveryTests
{
    [Theory]
    [InlineData("git@github.com:team/app.git")]
    [InlineData("https://github.com/team/app")]
    [InlineData("ssh://git@github.com/team/app.git")]
    public void Recognizes_repository(string remote) =>
        Assert.Equal("team/app", CheckoutService.RepositoryName(remote));

    [Theory]
    [InlineData("https://github.com.example.com/team/app")]
    [InlineData("https://github.com/team/../app")]
    [InlineData("https://user@github.com/team/app")]
    public void Rejects_unexpected_remotes(string remote) =>
        Assert.Throws<GitOperationException>(() => CheckoutService.RepositoryName(remote));

    [Fact]
    public async Task Local_policy_blocks_merge_but_keeps_preview()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var git = new GitService(new SecretRedactor());
        await repo.GitAsync("branch", "ticket");
        Assert.True(await GitService.LocalMergeEnabledAsync(repo.Path, CancellationToken.None));
        await repo.GitAsync("config", "--local", "kanbanshift.allowLocalMerge", "false");
        Assert.True((await git.PreviewMergeAsync(repo.Path, "ticket")).AlreadyUpToDate);
        var error = await Assert.ThrowsAsync<GitOperationException>(() => git.MergeAsync(repo.Path, "ticket"));
        Assert.Equal("merge_disabled", error.Code);
    }

    [Fact]
    public async Task Prepare_leaves_conflicts_for_review_without_moving_either_tip()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var git = new GitService(new SecretRedactor());
        await repo.GitAsync("switch", "-c", "ticket");
        repo.Write("README.md", "ticket change\n");
        await repo.GitAsync("commit", "-am", "ticket");
        await repo.PushFromOtherCloneAsync("README.md", "base change\n");
        await git.FetchAsync(repo.Path);
        var before = await git.GetStatusAsync(repo.Path);
        var sha = (await repo.GitAsync("rev-parse", "origin/main")).Trim();
        Assert.True((await git.CompareAsync(repo.Path, before, "origin/main", sha, CancellationToken.None)).HasConflicts);
        Assert.True((await git.GetStatusAsync(repo.Path)).IsClean);
        await git.PrepareConflictsAsync(repo.Path, sha, CancellationToken.None);
        Assert.Equal(sha, (await repo.GitAsync("rev-parse", "MERGE_HEAD")).Trim());
        Assert.Equal(before.HeadSha, (await git.GetStatusAsync(repo.Path)).HeadSha);
        await repo.GitAsync("merge", "--abort");
    }

    private sealed class TicketLease : ICheckoutTickets, IAsyncDisposable
    {
        private bool _held;

        public Task<IReadOnlyList<CheckoutUse>> DescribeAsync(string projectId, IReadOnlyList<CheckoutPlace> places, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CheckoutUse>>([new CheckoutUse(Busy: _held ? "busy" : null)]);

        public Task<IAsyncDisposable> HoldAsync(string projectId, IReadOnlyList<CheckoutHold> folders, CancellationToken ct)
        {
            _held = true;
            return Task.FromResult<IAsyncDisposable>(this);
        }

        public ValueTask DisposeAsync()
        {
            _held = false;
            return ValueTask.CompletedTask;
        }

        public Task DeliveryChangedAsync(string ticketId, bool? merged, CancellationToken ct) => Task.CompletedTask;

        public Task WorktreeRemovedAsync(string ticketId, bool branchDeleted, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task Checkout_merges_only_reviewed_tips_into_current_branch()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("switch", "-c", "feature");
        repo.Write("README.md", "feature change\n");
        await repo.GitAsync("commit", "-am", "feature");
        await repo.GitAsync("switch", "-c", "release", "main");
        var git = new GitService(new SecretRedactor());
        var service = new CheckoutService(git, new WorktreeService(git), new GitDiffService(), new TicketLease());
        var project = new ProjectDto("p", "p", repo.Path, "release", false, 0, null, "main");
        var id = (await service.ListAsync(project, default)).Single().Id;
        var request = new CheckoutRequest(null, null, false, null, false, null, null, false, false, null, "feature");
        var preview = Assert.IsType<CheckoutService.Comparison>(await service.WriteAsync(project, id, "compare", request, default));
        Assert.Equal("release", preview.Preview.TargetBranch);
        var confirmed = request with { Token = preview.Token };
        await repo.GitAsync("commit", "--allow-empty", "-m", "new tip");
        var stale = await Assert.ThrowsAsync<GitOperationException>(() => service.WriteAsync(project, id, "merge-current", confirmed, default));
        Assert.Equal("preview_stale", stale.Code);
        var fresh = Assert.IsType<CheckoutService.Comparison>(await service.WriteAsync(project, id, "compare", request, default));
        await service.WriteAsync(project, id, "merge-current", request with { Token = fresh.Token }, default);
        Assert.Equal("release", (await git.GetStatusAsync(repo.Path)).Branch);
        Assert.Equal(await repo.GitAsync("rev-parse", "main"), await repo.GitAsync("rev-parse", "origin/main"));
        Assert.True((await git.PreviewMergeAsync(repo.Path, "feature")).AlreadyUpToDate);
    }
}
