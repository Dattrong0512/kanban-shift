using KanbanShift.Modules.Workflow;

namespace KanbanShift.Tests;

/// <summary>D26: which Git directory a Done ticket's ref watcher follows, and which changes count.</summary>
public sealed class ManualChangeWatcherTest
{
    [Theory]
    [InlineData(@"refs\heads\PROJ-1-sign-in", true)]
    [InlineData(@"refs\remotes\origin\PROJ-1-sign-in", true)]
    [InlineData("packed-refs", true)]
    [InlineData("HEAD", true)]
    [InlineData(@"worktrees\PROJ-1\HEAD", true)]
    [InlineData(@"refs\heads\PROJ-1-sign-in.lock", false)]
    [InlineData(@"objects\ab\cdef", false)]
    [InlineData(@"worktrees\PROJ-1\index", false)]
    [InlineData("index", false)]
    public void Only_ref_updates_count(string relative, bool expected)
    {
        var gitDir = @"C:\repo\.git";

        Assert.Equal(expected, ManualChangeWatcher.IsRefChange(gitDir, Path.Combine(gitDir, relative)));
    }

    [Fact]
    public async Task A_linked_worktree_resolves_to_the_main_repository_git_dir()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var worktree = Path.Combine(repo.Root, "wt");
        await repo.GitAsync("worktree", "add", "-b", "PROJ-1-x", worktree);

        var main = Path.GetFullPath(Path.Combine(repo.Path, ".git"));
        Assert.Equal(main, ManualChangeWatcher.GitCommonDir(repo.Path), ignoreCase: true);
        Assert.Equal(main, ManualChangeWatcher.GitCommonDir(worktree), ignoreCase: true);
        Assert.Null(ManualChangeWatcher.GitCommonDir(repo.Root));
    }
}
