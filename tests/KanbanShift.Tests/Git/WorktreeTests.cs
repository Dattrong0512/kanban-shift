using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Git;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Tests;

public class WorktreeTests
{
    private static WorktreeService Service() => new(new GitService(new SecretRedactor()));

    private static WorkspaceRequest Ticket(WorkspaceMode mode = WorkspaceMode.Worktree, bool reuse = false, string title = "Fix login bug") =>
        new("PROJ-102", title, mode, null, reuse);

    [Theory]
    [InlineData(WorkspaceMode.Worktree)]
    [InlineData(WorkspaceMode.LocalBranch)]
    public async Task Remote_base_is_used_without_setting_a_push_target(WorkspaceMode mode)
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.PushFromOtherCloneAsync("remote.txt", "only upstream");
        await repo.GitAsync("fetch", "-q", "origin", "main:refs/remotes/origin/develop");
        var request = Ticket(mode) with { BaseBranch = "origin/develop" };
        var created = await Service().CreateAsync(repo.Path, Path.Combine(repo.Root, "wt"), "project", request);

        Assert.Equal("only upstream", File.ReadAllText(Path.Combine(created.Path, "remote.txt")));
        var status = await new GitService(new SecretRedactor()).GetStatusAsync(created.Path);
        Assert.Equal(created.Branch, status.Branch);
        Assert.Null(status.Upstream);
    }

    [Fact]
    public async Task Preview_uses_the_vietnamese_slug_and_ticket_folder_without_creating_anything()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var root = Path.Combine(repo.Root, "wt");

        var preview = await Service().PreviewAsync(repo.Path, root, "abc123", Ticket(title: VietnameseSamples.FixLoginBug));

        Assert.Equal(VietnameseSamples.FixLoginBugBranch, preview.Branch);
        Assert.Equal(WorktreeService.BesideProject(repo.Path, "PROJ-102"), preview.Path);
        Assert.Empty(preview.Problems);
        Assert.Contains($"git worktree add -b {VietnameseSamples.FixLoginBugBranch}", preview.Commands[0], StringComparison.Ordinal);
        Assert.False(Directory.Exists(preview.Path));
        Assert.DoesNotContain("PROJ-102", await repo.GitAsync("branch"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_then_reuse_and_detect_collisions()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var root = Path.Combine(repo.Root, "wt");
        var worktrees = Service();

        var created = await worktrees.CreateAsync(repo.Path, root, "abc123", Ticket());

        Assert.False(created.Reused);
        Assert.True(File.Exists(Path.Combine(created.Path, "README.md")));
        Assert.Equal(created.Branch, (await GitTestRepo.RunAsync(created.Path, "branch", "--show-current")).Trim());

        var again = await Assert.ThrowsAsync<GitOperationException>(() => worktrees.CreateAsync(repo.Path, root, "abc123", Ticket()));
        Assert.Equal("exists", again.Code);
        Assert.True((await worktrees.CreateAsync(repo.Path, root, "abc123", Ticket(reuse: true))).Reused);

        // The branch is now checked out in the worktree, so a local-branch workspace for it must refuse.
        var local = await worktrees.PreviewAsync(repo.Path, root, "abc123", Ticket(WorkspaceMode.LocalBranch));
        Assert.Contains(local.Problems, p => p.Contains("already checked out", StringComparison.Ordinal));

        var list = await worktrees.ListAsync(repo.Path);
        Assert.Equal(2, list.Count);
        Assert.True(list[0].IsMain);
    }

    [Fact]
    public async Task Remove_is_blocked_while_dirty_or_unpushed_and_keeps_the_branch()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var root = Path.Combine(repo.Root, "wt");
        var worktrees = Service();
        var created = await worktrees.CreateAsync(repo.Path, root, "abc123", Ticket());

        File.WriteAllText(Path.Combine(created.Path, "work.txt"), "wip");
        var dirty = await Assert.ThrowsAsync<GitOperationException>(() => worktrees.RemoveAsync(repo.Path, created.Path));
        Assert.Equal("dirty", dirty.Code);

        await GitTestRepo.RunAsync(created.Path, "add", "-A");
        await GitTestRepo.RunAsync(created.Path, "commit", "-q", "-m", "work");
        var unpushed = await Assert.ThrowsAsync<GitOperationException>(() => worktrees.RemoveAsync(repo.Path, created.Path));
        Assert.Equal("unpushed", unpushed.Code);

        await GitTestRepo.RunAsync(created.Path, "push", "-q", "-u", "origin", created.Branch);
        await worktrees.RemoveAsync(repo.Path, created.Path);

        Assert.False(Directory.Exists(created.Path));
        Assert.Contains(created.Branch, await repo.GitAsync("branch"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Local_branch_mode_refuses_a_dirty_main_tree_and_main_cannot_be_removed()
    {
        using var repo = await GitTestRepo.CreateAsync();
        repo.Write("src/app.txt", "dirty");
        var worktrees = Service();

        var ex = await Assert.ThrowsAsync<GitOperationException>(() =>
            worktrees.CreateAsync(repo.Path, Path.Combine(repo.Root, "wt"), "abc123", Ticket(WorkspaceMode.LocalBranch)));
        Assert.Equal("preview_problems", ex.Code);

        var main = await Assert.ThrowsAsync<GitOperationException>(() => worktrees.RemoveAsync(repo.Path, repo.Path));
        Assert.Equal("main_worktree", main.Code);
    }

    [Fact]
    public async Task Existing_legacy_worktree_under_app_data_root_is_preserved_while_new_tickets_go_beside_project()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var root = Path.Combine(repo.Root, "wt");
        var worktrees = Service();

        // Simulate a ticket started before D29 moved new worktrees beside the project.
        const string legacyBranch = "PROJ-50-Legacy-ticket";
        var legacyPath = Path.Combine(root, "abc123", "PROJ-50");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);
        await repo.GitAsync("worktree", "add", "-b", legacyBranch, legacyPath, "main");

        var legacyPreview = await worktrees.PreviewAsync(repo.Path, root, "abc123",
            new WorkspaceRequest("PROJ-50", "Legacy ticket", WorkspaceMode.Worktree, null, ReuseExisting: true));
        Assert.Equal(Path.GetFullPath(legacyPath), legacyPreview.Path);
        Assert.True(legacyPreview.CanReuse);

        var freshPreview = await worktrees.PreviewAsync(repo.Path, root, "abc123",
            new WorkspaceRequest("PROJ-51", "Fresh ticket", WorkspaceMode.Worktree, null, ReuseExisting: false));
        Assert.Equal(WorktreeService.BesideProject(repo.Path, "PROJ-51"), freshPreview.Path);
    }

    [Fact]
    public async Task Preview_preserves_full_title_case_branch_and_strips_redundant_ticket_key()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var root = Path.Combine(repo.Root, "wt");
        var worktrees = Service();

        var full = await worktrees.PreviewAsync(
            repo.Path,
            root,
            "abc123",
            new WorkspaceRequest(
                "SHOP-1010",
                "Online Store: Add Gift Card Option 1 - Checkout Page Layout & Customer Email Notification",
                WorkspaceMode.Worktree,
                null,
                ReuseExisting: false));
        Assert.Equal(
            "SHOP-1010-Online-Store-Add-Gift-Card-Option-1-Checkout-Page-Layout-Customer-Email-Notification",
            full.Branch);
        Assert.Empty(full.Problems);

        var bareKey = await worktrees.PreviewAsync(
            repo.Path,
            root,
            "abc123",
            new WorkspaceRequest("SHOP-1051", "SHOP-1051", WorkspaceMode.Worktree, null, ReuseExisting: false));
        Assert.Equal("SHOP-1051", bareKey.Branch);
        Assert.Empty(bareKey.Problems);
    }

    [Theory]
    [InlineData("proj-1")]
    [InlineData("PROJ")]
    [InlineData("--force")]
    [InlineData("PROJ-1; rm")]
    public async Task Invalid_ticket_keys_are_rejected(string key)
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);

        var ex = await Assert.ThrowsAsync<GitOperationException>(() =>
            Service().PreviewAsync(repo.Path, repo.Root, "abc123", new WorkspaceRequest(key, "t", WorkspaceMode.Worktree, null, false)));

        Assert.Equal("invalid_issue_key", ex.Code);
    }

    [Fact]
    public async Task Custom_branch_name_and_local_branch_reuse_current_branch_work_even_when_dirty()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var root = Path.Combine(repo.Root, "wt");
        var worktrees = Service();

        // Explicit custom branch name is validated and used instead of BranchSlug.ForTicket.
        var customPreview = await worktrees.PreviewAsync(
            repo.Path,
            root,
            "abc123",
            new WorkspaceRequest("SHOP-1010", "Original title", WorkspaceMode.Worktree, null, ReuseExisting: false, BranchName: "feature/SHOP-1010-Custom"));
        Assert.Equal("feature/SHOP-1010-Custom", customPreview.Branch);
        Assert.Empty(customPreview.Problems);

        var badBranch = await Assert.ThrowsAsync<GitOperationException>(() => worktrees.PreviewAsync(
            repo.Path,
            root,
            "abc123",
            new WorkspaceRequest("SHOP-1010", "Original title", WorkspaceMode.Worktree, null, ReuseExisting: false, BranchName: "bad branch..name")));
        Assert.Equal("invalid_branch", badBranch.Code);

        // Dirty main checkout: LocalBranch + ReuseExisting stays directly on main without blocking or switching.
        repo.Write("src/app.txt", "uncommitted work on main");
        var reuseOmitted = await worktrees.PreviewAsync(
            repo.Path,
            root,
            "abc123",
            new WorkspaceRequest("SHOP-1010", "Stay on main", WorkspaceMode.LocalBranch, null, ReuseExisting: true));
        Assert.Equal("main", reuseOmitted.Branch);
        Assert.True(reuseOmitted.CanReuse);
        Assert.True(reuseOmitted.MainTreeDirty);
        Assert.Empty(reuseOmitted.Problems);
        Assert.Equal($"(use current branch main in {Path.GetFullPath(repo.Path)})", Assert.Single(reuseOmitted.Commands));

        var reuseExplicit = await worktrees.CreateAsync(
            repo.Path,
            root,
            "abc123",
            new WorkspaceRequest("SHOP-1010", "Stay on main", WorkspaceMode.LocalBranch, null, ReuseExisting: true, BranchName: "main"));
        Assert.Equal("main", reuseExplicit.Branch);
        Assert.Equal(Path.GetFullPath(repo.Path), reuseExplicit.Path);
        Assert.Equal(WorkspaceMode.LocalBranch, reuseExplicit.Mode);
        Assert.True(reuseExplicit.Reused);
        Assert.Equal("uncommitted work on main", File.ReadAllText(Path.Combine(repo.Path, "src/app.txt")));
    }

    [Fact]
    public async Task Default_base_branch_priority_and_resolved_base_sha_are_returned()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.PushFromOtherCloneAsync("dev.txt", "from develop");
        await repo.GitAsync("fetch", "-q", "origin", "main:refs/remotes/origin/develop");
        var expectedDevelopSha = (await repo.GitAsync("rev-parse", "origin/develop^{commit}")).Trim();

        var worktrees = Service();
        var request = new WorkspaceRequest("PROJ-200", "Honor project default base", WorkspaceMode.Worktree, null, ReuseExisting: false,
            DefaultBaseBranch: "origin/develop");
        var preview = await worktrees.PreviewAsync(repo.Path, Path.Combine(repo.Root, "wt"), "abc123", request);

        Assert.Equal("origin/develop", preview.BaseBranch);
        Assert.Equal(expectedDevelopSha, preview.BaseSha);

        var created = await worktrees.CreateAsync(repo.Path, Path.Combine(repo.Root, "wt"), "abc123", request);
        Assert.Equal("origin/develop", created.BaseBranch);
        Assert.Equal(expectedDevelopSha, created.BaseSha);
    }

    [Theory]
    [InlineData("master")]
    [InlineData("trunk")]
    public async Task A_deleted_default_uses_the_current_local_branch_without_an_upstream(string branch)
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        await repo.GitAsync("branch", "-m", branch);
        await repo.GitAsync("symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/main");
        var head = (await repo.GitAsync("rev-parse", "HEAD")).Trim();
        var worktrees = Service();
        var request = Ticket() with { DefaultBaseBranch = "main" };

        var preview = await worktrees.PreviewAsync(repo.Path, repo.Root, "abc123", request);
        Assert.Empty(preview.Problems);
        Assert.Equal(branch, preview.BaseBranch);
        Assert.Equal(head, preview.BaseSha);

        var created = await worktrees.CreateAsync(repo.Path, repo.Root, "abc123", request);
        Assert.Equal(branch, created.BaseBranch);
        Assert.Equal(head, (await GitTestRepo.RunAsync(created.Path, "rev-parse", "HEAD")).Trim());
        Assert.Null((await new GitService(new SecretRedactor()).GetStatusAsync(created.Path)).Upstream);
    }

    [Fact]
    public async Task Reusing_the_only_local_branch_has_a_snapshot_without_a_tracked_base()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        await repo.GitAsync("branch", "-m", "trunk");
        var request = Ticket(WorkspaceMode.LocalBranch, reuse: true) with { DefaultBaseBranch = "gone" };

        var created = await Service().CreateAsync(repo.Path, repo.Root, "abc123", request);

        Assert.True(created.Reused);
        Assert.Equal("trunk", created.Branch);
        Assert.Null(created.BaseBranch);
        Assert.Equal((await repo.GitAsync("rev-parse", "HEAD")).Trim(), created.BaseSha);
    }

    [Theory]
    [InlineData(WorkspaceMode.Worktree)]
    [InlineData(WorkspaceMode.LocalBranch)]
    public async Task A_repository_without_any_commit_opens_a_ticket_branch_and_preserves_existing_files(WorkspaceMode mode)
    {
        using var temp = new TempDir();
        var repo = Directory.CreateDirectory(Path.Combine(temp.Path, "repo")).FullName;
        await GitTestRepo.RunAsync(repo, "init", "-q", "-b", "trunk");
        await File.WriteAllTextAsync(Path.Combine(repo, "staged.txt"), "staged");
        await File.WriteAllTextAsync(Path.Combine(repo, "loose.txt"), "untracked");
        await GitTestRepo.RunAsync(repo, "add", "staged.txt");
        var request = Ticket(mode) with { BaseBranch = "trunk" };
        var worktrees = Service();

        var preview = await worktrees.PreviewAsync(repo, temp.Path, "abc123", request);

        Assert.True(preview.Unborn);
        Assert.Empty(preview.Problems);
        Assert.Null(preview.BaseBranch);
        Assert.Null(preview.BaseSha);

        var created = await worktrees.CreateAsync(repo, temp.Path, "abc123", request);
        var status = await new GitService(new SecretRedactor()).GetStatusAsync(created.Path);
        Assert.Equal(preview.Branch, status.Branch);
        Assert.False(status.HasCommits);
        Assert.Null(status.Upstream);
        Assert.Null(created.BaseBranch);
        Assert.Null(created.BaseSha);
        Assert.Equal("staged.txt", (await GitTestRepo.RunAsync(repo, "diff", "--cached", "--name-only")).Trim());
        Assert.Equal("untracked", await File.ReadAllTextAsync(Path.Combine(repo, "loose.txt")));

        if (mode == WorkspaceMode.Worktree)
        {
            Assert.True(status.IsClean);
            Assert.Equal("trunk", (await GitTestRepo.RunAsync(repo, "branch", "--show-current")).Trim());
            await worktrees.RemoveAsync(repo, created.Path);
            Assert.False(Directory.Exists(created.Path));
        }
    }
}
