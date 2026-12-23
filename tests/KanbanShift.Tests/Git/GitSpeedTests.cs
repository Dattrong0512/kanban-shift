using System.Collections.Concurrent;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Git;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Tests;

/// <summary>Every Git process costs about 0.1 s on a laptop, so the number of processes is the speed.</summary>
public class GitSpeedTests
{
    [Fact]
    public void Git_runs_without_the_cmd_wrapper_when_the_real_program_is_next_to_it()
    {
        var root = Directory.CreateTempSubdirectory("ks-git-").FullName;

        try
        {
            var wrapper = Path.Combine(root, "cmd", "git.exe");
            var real = Path.Combine(root, "mingw64", "bin", "git.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(wrapper)!);
            File.WriteAllText(wrapper, "");
            Assert.Equal(wrapper, GitRunner.WithoutWrapper(wrapper));

            Directory.CreateDirectory(Path.GetDirectoryName(real)!);
            File.WriteAllText(real, "");
            Assert.Equal(real, GitRunner.WithoutWrapper(wrapper));
            Assert.Equal(real, GitRunner.WithoutWrapper(real));
            Assert.Null(GitRunner.WithoutWrapper(null));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(null, false, "main")]
    [InlineData(null, true, "origin/main")]
    [InlineData("develop", true, "develop")]
    public async Task Listing_branches_finds_the_default_base_with_one_process(string? preferred, bool originHead, string expected)
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("branch", "develop");

        if (originHead)
        {
            await repo.GitAsync("fetch", "-q", "origin");
            await repo.GitAsync("remote", "set-head", "origin", "main");
        }

        var spawns = new ConcurrentBag<string>();
        using (GitRunner.TrackSpawns((_, args) => spawns.Add(string.Join(' ', args))))
        {
            var branches = await new GitService(new SecretRedactor()).GetBranchesAsync(repo.Path, preferred);
            Assert.Equal(expected, branches.DefaultBase);
        }

        Assert.Single(spawns);
    }

    [Fact]
    public async Task Listing_branches_still_accepts_a_preferred_base_that_is_not_a_branch()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("tag", "v1");

        var git = new GitService(new SecretRedactor());

        Assert.Equal("v1", (await git.GetBranchesAsync(repo.Path, "v1")).DefaultBase);
        Assert.Equal("main", (await git.GetBranchesAsync(repo.Path, "gone")).DefaultBase);
    }

    [Fact]
    public async Task Creating_a_worktree_asks_for_parallel_checkout_and_repeats_no_git_command()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var spawns = new ConcurrentBag<string>();

        using (GitRunner.TrackSpawns((_, args) => spawns.Add(string.Join(' ', args))))
        {
            var request = new WorkspaceRequest("PROJ-102", "Fix login bug", WorkspaceMode.Worktree, "main", ReuseExisting: false);
            var created = await new WorktreeService(new GitService(new SecretRedactor()))
                .CreateAsync(repo.Path, Path.Combine(repo.Root, "wt"), "project", request);
            Assert.True(File.Exists(Path.Combine(created.Path, "README.md")));
        }

        Assert.Equal(spawns.Count, spawns.Distinct().Count());
        Assert.True(spawns.Count <= 6, $"Expected at most 6 Git processes, got {spawns.Count}: {string.Join("; ", spawns)}");
        Assert.Contains(spawns, s => s.StartsWith("-c checkout.workers=4 worktree add", StringComparison.Ordinal));
        Assert.Contains("update-index -q --refresh", spawns);
    }

    [Fact]
    public async Task Preview_finds_the_default_base_from_the_branch_list()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var spawns = new ConcurrentBag<string>();

        using (GitRunner.TrackSpawns((_, args) => spawns.Add(string.Join(' ', args))))
        {
            var request = new WorkspaceRequest("PROJ-102", "Fix login bug", WorkspaceMode.Worktree, null, ReuseExisting: false);
            var preview = await new WorktreeService(new GitService(new SecretRedactor()))
                .PreviewAsync(repo.Path, Path.Combine(repo.Root, "wt"), "project", request);
            Assert.Equal("main", preview.BaseBranch);
            Assert.NotNull(preview.BaseSha);
        }

        Assert.DoesNotContain(spawns, s => s.StartsWith("symbolic-ref", StringComparison.Ordinal));
        Assert.Single(spawns, s => s.StartsWith("rev-parse", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_default_base_stays_the_remote_branch_when_a_tag_has_the_same_name()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("fetch", "-q", "origin");
        await repo.GitAsync("remote", "set-head", "origin", "main");
        var remoteMain = (await repo.GitAsync("rev-parse", "refs/remotes/origin/main")).Trim();
        await repo.GitAsync("commit", "-q", "--allow-empty", "-m", "only on the tag");
        await repo.GitAsync("tag", "origin/main");

        var branches = await new GitService(new SecretRedactor()).GetBranchesAsync(repo.Path);

        Assert.Equal(remoteMain, (await repo.GitAsync("rev-parse", branches.DefaultBase!)).Trim());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("main")]
    public async Task The_default_base_is_the_main_branch_even_when_a_tag_is_called_main(string? preferred)
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("branch", "master");
        var main = (await repo.GitAsync("rev-parse", "refs/heads/main")).Trim();
        await repo.GitAsync("switch", "-q", "--detach");
        await repo.GitAsync("commit", "-q", "--allow-empty", "-m", "only on the tag");
        await repo.GitAsync("tag", "main");

        var branches = await new GitService(new SecretRedactor()).GetBranchesAsync(repo.Path, preferred);

        Assert.Equal("heads/main", branches.DefaultBase);
        Assert.Equal(main, (await repo.GitAsync("rev-parse", branches.DefaultBase!)).Trim());
    }
}
