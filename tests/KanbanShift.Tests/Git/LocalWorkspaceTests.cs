using KanbanShift.Modules.Git;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

public sealed class LocalWorkspaceTests
{
    [Fact]
    public async Task Applies_committed_and_uncommitted_work_and_leaves_the_index_clean()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await HostFixture.StartAsync();
        Assert.NotNull(host.App.Services.GetRequiredService<LocalWorkspace>());
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var mergeBase = (await repo.GitAsync("rev-parse", "HEAD")).Trim();
        var worktree = Path.Combine(repo.Root, "ticket");
        await repo.GitAsync("worktree", "add", "-b", "ticket", worktree);

        await File.WriteAllTextAsync(Path.Combine(worktree, "src", "app.txt"), "ticket\n two\nthree\n", ct);
        await GitTestRepo.RunAsync(worktree, "add", "--", "src/app.txt");
        await GitTestRepo.RunAsync(worktree, "commit", "-m", "Edit the app");
        await File.WriteAllTextAsync(Path.Combine(worktree, "README.md"), "updated in the worktree\n", ct);
        await GitTestRepo.RunAsync(worktree, "add", "--", "README.md");
        byte[] binary = [0, 71, 255];
        await File.WriteAllBytesAsync(Path.Combine(worktree, "new.bin"), binary, ct);

        repo.Write("main-only.txt", "primary change\n");
        await repo.GitAsync("add", "--", "main-only.txt");
        await repo.GitAsync("commit", "-m", "Add a primary file");
        var primaryHead = (await repo.GitAsync("rev-parse", "HEAD")).Trim();
        var ticketIndex = await GitTestRepo.RunAsync(worktree, "diff", "--cached", "--name-only");

        await LocalWorkspace.ApplyChangesAsync(worktree, repo.Path, mergeBase, ct);

        Assert.Equal("ticket\n two\nthree\n", await File.ReadAllTextAsync(Path.Combine(repo.Path, "src", "app.txt"), ct));
        Assert.Equal("updated in the worktree\n", await File.ReadAllTextAsync(Path.Combine(repo.Path, "README.md"), ct));
        Assert.Equal(binary, await File.ReadAllBytesAsync(Path.Combine(repo.Path, "new.bin"), ct));
        Assert.Equal("primary change\n", await File.ReadAllTextAsync(Path.Combine(repo.Path, "main-only.txt"), ct));
        Assert.Equal(primaryHead, (await repo.GitAsync("rev-parse", "HEAD")).Trim());
        Assert.Empty((await repo.GitAsync("diff", "--cached", "--name-only")).Trim());
        Assert.Equal(ticketIndex, await GitTestRepo.RunAsync(worktree, "diff", "--cached", "--name-only"));
    }

    [Fact]
    public async Task Leaves_the_primary_checkout_untouched_when_the_apply_conflicts()
    {
        var ct = TestContext.Current.CancellationToken;
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var mergeBase = (await repo.GitAsync("rev-parse", "HEAD")).Trim();
        var worktree = Path.Combine(repo.Root, "ticket");
        await repo.GitAsync("worktree", "add", "-b", "ticket", worktree);

        await File.WriteAllTextAsync(Path.Combine(worktree, "src", "app.txt"), "ticket\ntwo\nthree\n", ct);
        await File.WriteAllTextAsync(Path.Combine(worktree, "new.txt"), "also from the worktree\n", ct);
        repo.Write("src/app.txt", "primary\ntwo\nthree\n");
        await repo.GitAsync("add", "--", "src/app.txt");
        await repo.GitAsync("commit", "-m", "Edit the primary app");

        var error = await Assert.ThrowsAsync<GitOperationException>(() => LocalWorkspace.ApplyChangesAsync(worktree, repo.Path, mergeBase, ct));

        Assert.Equal("apply_conflict", error.Code);
        Assert.Contains("src/app.txt", error.Message);
        Assert.Equal("primary\ntwo\nthree\n", await File.ReadAllTextAsync(Path.Combine(repo.Path, "src", "app.txt"), ct));
        Assert.False(File.Exists(Path.Combine(repo.Path, "new.txt")));
        Assert.Empty((await repo.GitAsync("status", "--porcelain")).Trim());
        Assert.Empty((await GitTestRepo.RunAsync(worktree, "diff", "--cached", "--name-only")).Trim());
    }
}
