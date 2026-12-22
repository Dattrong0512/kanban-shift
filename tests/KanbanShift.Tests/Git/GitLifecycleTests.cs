using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.Git;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Tests;

/// <summary>Real-Git integration tests for P0/P1 Git lifecycle features: merge preview, safe cleanup, branch sync, commits &amp; revert (D26).</summary>
public sealed class GitLifecycleTests
{
    private static GitService CreateGit() => new(new SecretRedactor());

    private static WorktreeService CreateWorktrees(GitService? git = null) => new(git ?? CreateGit());

    // ================================================================ 1. Pre-Merge Conflict Detection

    [Fact]
    public async Task PreviewMerge_reports_clean_already_up_to_date_dirty_and_conflicting_merges_without_touching_tree()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var git = CreateGit();

        // Create a branch with 0 new commits -> AlreadyUpToDate.
        await repo.GitAsync("branch", "even-branch");
        var upToDate = await git.PreviewMergeAsync(repo.Path, "even-branch");
        Assert.Equal("even-branch", upToDate.SourceBranch);
        Assert.Equal("main", upToDate.TargetBranch);
        Assert.True(upToDate.AlreadyUpToDate);
        Assert.False(upToDate.HasConflicts);
        Assert.True(upToDate.CanMerge);
        Assert.False(upToDate.TargetDirty);
        Assert.Equal(0, upToDate.AheadCommits);
        Assert.Equal(0, upToDate.BehindCommits);
        Assert.Empty(upToDate.ConflictingFiles);

        // Create a clean feature branch with 1 commit ahead.
        await repo.GitAsync("switch", "-q", "-c", "feature/clean");
        repo.Write("feature.txt", "new feature\n");
        await repo.GitAsync("add", "feature.txt");
        await repo.GitAsync("commit", "-q", "-m", "add feature");
        await repo.GitAsync("switch", "-q", "main");

        var clean = await git.PreviewMergeAsync(repo.Path, "feature/clean");
        Assert.Equal("feature/clean", clean.SourceBranch);
        Assert.Equal("main", clean.TargetBranch);
        Assert.True(clean.CanMerge);
        Assert.False(clean.HasConflicts);
        Assert.False(clean.AlreadyUpToDate);
        Assert.False(clean.TargetDirty);
        Assert.Equal(1, clean.AheadCommits);
        Assert.Equal(0, clean.BehindCommits);
        Assert.Empty(clean.ConflictingFiles);

        // Dirty target checkout: no conflicts, but TargetDirty == true and CanMerge == false.
        repo.Write("README.md", "# dirty uncommitted\n");
        var dirty = await git.PreviewMergeAsync(repo.Path, "feature/clean");
        Assert.True(dirty.TargetDirty);
        Assert.False(dirty.HasConflicts);
        Assert.False(dirty.CanMerge);
        Assert.Equal(1, dirty.AheadCommits);

        // Restore clean target, then create real conflicting edits on main and feature/conflict.
        await repo.GitAsync("checkout", "--", "README.md");
        await repo.GitAsync("switch", "-q", "-c", "feature/conflict");
        repo.Write("src/app.txt", "feature line 1\ntwo\nthree\n");
        await repo.GitAsync("add", "src/app.txt");
        await repo.GitAsync("commit", "-q", "-m", "feature edit");

        await repo.GitAsync("switch", "-q", "main");
        repo.Write("src/app.txt", "main line 1\ntwo\nthree\n");
        await repo.GitAsync("add", "src/app.txt");
        await repo.GitAsync("commit", "-q", "-m", "main edit");

        var conflict = await git.PreviewMergeAsync(repo.Path, "feature/conflict");
        Assert.False(conflict.CanMerge);
        Assert.True(conflict.HasConflicts);
        Assert.False(conflict.AlreadyUpToDate);
        Assert.False(conflict.TargetDirty);
        Assert.Equal(1, conflict.AheadCommits);
        Assert.Equal(1, conflict.BehindCommits);
        Assert.Equal(["src/app.txt"], conflict.ConflictingFiles);
        Assert.False(string.IsNullOrWhiteSpace(conflict.Detail));

        // Verify read-only guarantee: working tree remains 100% clean with no MERGE_HEAD.
        var afterStatus = await git.GetStatusAsync(repo.Path);
        Assert.True(afterStatus.IsClean);
        Assert.False(File.Exists(Path.Combine(repo.Path, ".git", "MERGE_HEAD")));
        Assert.Equal("main line 1\ntwo\nthree\n", await File.ReadAllTextAsync(Path.Combine(repo.Path, "src", "app.txt")));
    }

    [Fact]
    public async Task PreviewMerge_rejects_same_branch_unknown_branch_and_detached_head()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var git = CreateGit();

        var same = await Assert.ThrowsAsync<GitOperationException>(() => git.PreviewMergeAsync(repo.Path, "main"));
        Assert.Equal("same_branch", same.Code);

        var unknown = await Assert.ThrowsAsync<GitOperationException>(() => git.PreviewMergeAsync(repo.Path, "does-not-exist"));
        Assert.Equal("unknown_ref", unknown.Code);

        await repo.GitAsync("branch", "other");
        var headSha = (await repo.GitAsync("rev-parse", "HEAD")).Trim();
        await repo.GitAsync("checkout", "-q", "--detach", headSha);

        var detached = await Assert.ThrowsAsync<GitOperationException>(() => git.PreviewMergeAsync(repo.Path, "other"));
        Assert.Equal("detached", detached.Code);
    }

    // ================================================================ 2. Post-Merge Cleanup & Safe Branch Delete

    [Fact]
    public async Task Cleanup_removes_merged_worktree_and_deletes_merged_branch_safely()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var git = CreateGit();
        var worktrees = CreateWorktrees(git);
        var wtRoot = Path.Combine(repo.Root, "wt");

        var created = await worktrees.CreateAsync(
            repo.Path,
            wtRoot,
            "abc123",
            new WorkspaceRequest("PROJ-10", "Add feature", WorkspaceMode.Worktree, null, ReuseExisting: false));

        // Commit inside worktree (unmerged and unpushed since repo has no remote).
        await File.WriteAllTextAsync(Path.Combine(created.Path, "work.txt"), "done\n");
        await GitTestRepo.RunAsync(created.Path, "add", "work.txt");
        await GitTestRepo.RunAsync(created.Path, "commit", "-q", "-m", "ticket work");

        // Unmerged & unpushed worktree must be refused.
        var unmerged = await Assert.ThrowsAsync<GitOperationException>(() =>
            worktrees.CleanupAsync(repo.Path, created.Path, created.Branch, deleteBranch: true));
        Assert.Equal("unmerged_or_unpushed", unmerged.Code);
        Assert.True(Directory.Exists(created.Path));

        // Dirty worktree must be refused even before checking merge status.
        await File.WriteAllTextAsync(Path.Combine(created.Path, "dirty.txt"), "wip\n");
        var dirty = await Assert.ThrowsAsync<GitOperationException>(() =>
            worktrees.CleanupAsync(repo.Path, created.Path, created.Branch, deleteBranch: true));
        Assert.Equal("dirty", dirty.Code);
        File.Delete(Path.Combine(created.Path, "dirty.txt"));

        // Merge ticket branch into main checkout.
        var mergeResult = await git.MergeAsync(repo.Path, created.Branch);
        Assert.Equal("main", mergeResult.TargetBranch);
        Assert.Null(mergeResult.Cleanup);

        // Now cleanup removes the worktree AND safely deletes the merged local branch.
        var cleanup = await worktrees.CleanupAsync(repo.Path, created.Path, created.Branch, deleteBranch: true);
        Assert.True(cleanup.WorktreeRemoved);
        Assert.True(cleanup.BranchDeleted);
        Assert.Equal(Path.GetFullPath(created.Path), cleanup.RemovedWorktreePath);
        Assert.Equal(created.Branch, cleanup.DeletedBranch);
        Assert.False(Directory.Exists(created.Path));

        var remainingBranches = await git.GetBranchesAsync(repo.Path);
        Assert.DoesNotContain(remainingBranches.Local, b => b.Name == created.Branch);
    }

    [Fact]
    public async Task Cleanup_and_DeleteBranch_refuse_main_worktree_current_branch_and_unmerged_branch()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var git = CreateGit();
        var worktrees = CreateWorktrees(git);

        // Main worktree cannot be removed.
        var mainErr = await Assert.ThrowsAsync<GitOperationException>(() =>
            worktrees.CleanupAsync(repo.Path, repo.Path, null, deleteBranch: false));
        Assert.Equal("main_worktree", mainErr.Code);

        // Current branch cannot be deleted.
        var currentCleanup = await Assert.ThrowsAsync<GitOperationException>(() =>
            worktrees.CleanupAsync(repo.Path, null, "main", deleteBranch: true));
        Assert.Equal("branch_checked_out", currentCleanup.Code);

        var currentDelete = await Assert.ThrowsAsync<GitOperationException>(() =>
            git.DeleteBranchAsync(repo.Path, "main"));
        Assert.Equal("branch_checked_out", currentDelete.Code);

        // Unmerged local branch cannot be deleted (safe git branch -d only, never -D).
        await repo.GitAsync("switch", "-q", "-c", "unmerged-topic");
        repo.Write("topic.txt", "unmerged\n");
        await repo.GitAsync("add", "topic.txt");
        await repo.GitAsync("commit", "-q", "-m", "unmerged commit");
        await repo.GitAsync("switch", "-q", "main");

        var notMerged = await Assert.ThrowsAsync<GitOperationException>(() =>
            git.DeleteBranchAsync(repo.Path, "unmerged-topic"));
        Assert.Equal("branch_not_merged", notMerged.Code);

        var branches = await git.GetBranchesAsync(repo.Path);
        Assert.Contains(branches.Local, b => b.Name == "unmerged-topic");

        // After merging, DeleteBranchAsync succeeds.
        await git.MergeAsync(repo.Path, "unmerged-topic");
        await git.DeleteBranchAsync(repo.Path, "unmerged-topic");
        branches = await git.GetBranchesAsync(repo.Path);
        Assert.DoesNotContain(branches.Local, b => b.Name == "unmerged-topic");
    }

    // ================================================================ 3. Sync Branch from Target/Base Branch

    [Fact]
    public async Task SyncFromBase_supports_merge_and_rebase_strategies_up_to_date_and_fetch_first()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: true);
        var git = CreateGit();

        // Create topic branch from main with its own non-conflicting commit.
        await repo.GitAsync("switch", "-q", "-c", "feature/sync-merge");
        repo.Write("topic-merge.txt", "topic\n");
        await repo.GitAsync("add", "topic-merge.txt");
        await repo.GitAsync("commit", "-q", "-m", "topic merge commit");

        // Advance main with a separate commit.
        await repo.GitAsync("switch", "-q", "main");
        repo.Write("base-update.txt", "from main\n");
        await repo.GitAsync("add", "base-update.txt");
        await repo.GitAsync("commit", "-q", "-m", "main update");

        // Sync feature/sync-merge using merge strategy.
        await repo.GitAsync("switch", "-q", "feature/sync-merge");
        var merged = await git.SyncFromBaseAsync(repo.Path, "main", "merge", fetchFirst: false);
        Assert.Equal("feature/sync-merge", merged.Branch);
        Assert.Equal("main", merged.BaseBranch);
        Assert.Equal("merge", merged.Strategy);
        Assert.False(merged.AlreadyUpToDate);
        Assert.Equal("from main\n", await File.ReadAllTextAsync(Path.Combine(repo.Path, "base-update.txt")));

        // Syncing again reports AlreadyUpToDate == true.
        var again = await git.SyncFromBaseAsync(repo.Path, "main", "merge", fetchFirst: false);
        Assert.True(again.AlreadyUpToDate);
        Assert.Equal(merged.HeadSha, again.HeadSha);

        // Now test rebase strategy on a second branch from initial commit.
        await repo.GitAsync("switch", "-q", "-c", "feature/sync-rebase", "HEAD~1");
        repo.Write("topic-rebase.txt", "rebase topic\n");
        await repo.GitAsync("add", "topic-rebase.txt");
        await repo.GitAsync("commit", "-q", "-m", "topic rebase commit");

        var rebased = await git.SyncFromBaseAsync(repo.Path, "main", "rebase", fetchFirst: false);
        Assert.Equal("feature/sync-rebase", rebased.Branch);
        Assert.Equal("main", rebased.BaseBranch);
        Assert.Equal("rebase", rebased.Strategy);
        Assert.False(rebased.AlreadyUpToDate);
        Assert.Equal("from main\n", await File.ReadAllTextAsync(Path.Combine(repo.Path, "base-update.txt")));
        Assert.Equal("rebase topic\n", await File.ReadAllTextAsync(Path.Combine(repo.Path, "topic-rebase.txt")));

        // Verify linear rebase history (HEAD is not a merge commit).
        var commits = await git.ListCommitsAsync(repo.Path, limit: 3);
        Assert.False(commits[0].IsMerge);
        Assert.Equal("topic rebase commit", commits[0].Subject);

        // Verify fetchFirst pulls remote commits into origin/main before syncing.
        await repo.PushFromOtherCloneAsync("remote-sync.txt", "from remote\n");
        var fetchedSync = await git.SyncFromBaseAsync(repo.Path, "origin/main", "merge", fetchFirst: true);
        Assert.False(fetchedSync.AlreadyUpToDate);
        Assert.Equal("from remote\n", await File.ReadAllTextAsync(Path.Combine(repo.Path, "remote-sync.txt")));
    }

    [Theory]
    [InlineData("merge")]
    [InlineData("rebase")]
    public async Task SyncFromBase_auto_aborts_on_conflict_leaving_working_tree_clean(string strategy)
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var git = CreateGit();

        await repo.GitAsync("switch", "-q", "-c", "feature/conflict-sync");
        repo.Write("src/app.txt", "branch change\ntwo\nthree\n");
        await repo.GitAsync("add", "src/app.txt");
        await repo.GitAsync("commit", "-q", "-m", "branch edit");
        var originalHead = (await repo.GitAsync("rev-parse", "HEAD")).Trim();

        await repo.GitAsync("switch", "-q", "main");
        repo.Write("src/app.txt", "main change\ntwo\nthree\n");
        await repo.GitAsync("add", "src/app.txt");
        await repo.GitAsync("commit", "-q", "-m", "main edit");

        await repo.GitAsync("switch", "-q", "feature/conflict-sync");

        var ex = await Assert.ThrowsAsync<GitOperationException>(() =>
            git.SyncFromBaseAsync(repo.Path, "main", strategy, fetchFirst: false));
        Assert.Equal("sync_conflict", ex.Code);

        // Working tree, HEAD, and git state directories must be 100% clean.
        var status = await git.GetStatusAsync(repo.Path);
        Assert.True(status.IsClean);
        Assert.Equal("feature/conflict-sync", status.Branch);
        Assert.Equal(originalHead, status.HeadSha);
        Assert.False(File.Exists(Path.Combine(repo.Path, ".git", "MERGE_HEAD")));
        Assert.False(Directory.Exists(Path.Combine(repo.Path, ".git", "rebase-merge")));
        Assert.False(Directory.Exists(Path.Combine(repo.Path, ".git", "rebase-apply")));
        Assert.Equal("branch change\ntwo\nthree\n", await File.ReadAllTextAsync(Path.Combine(repo.Path, "src", "app.txt")));
    }

    [Fact]
    public async Task SyncFromBase_rejects_invalid_strategy_dirty_tree_and_same_branch()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var git = CreateGit();

        var badStrategy = await Assert.ThrowsAsync<GitOperationException>(() =>
            git.SyncFromBaseAsync(repo.Path, "main", "squash", fetchFirst: false));
        Assert.Equal("invalid_strategy", badStrategy.Code);

        var sameBranch = await Assert.ThrowsAsync<GitOperationException>(() =>
            git.SyncFromBaseAsync(repo.Path, "main", "merge", fetchFirst: false));
        Assert.Equal("same_branch", sameBranch.Code);

        await repo.GitAsync("switch", "-q", "-c", "feature/dirty");
        repo.Write("src/app.txt", "uncommitted\n");
        var dirty = await Assert.ThrowsAsync<GitOperationException>(() =>
            git.SyncFromBaseAsync(repo.Path, "main", "merge", fetchFirst: false));
        Assert.Equal("dirty", dirty.Code);
        Assert.Equal("uncommitted\n", await File.ReadAllTextAsync(Path.Combine(repo.Path, "src", "app.txt")));
    }

    // ================================================================ 4. Safe Commit Revert & Recent Commits

    [Fact]
    public async Task ListCommits_and_RevertCommit_create_non_destructive_revert_and_enforce_safety_guards()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var git = CreateGit();

        await repo.GitAsync("switch", "-q", "-c", "feature/commits");
        repo.Write("notes.txt", "first line\n");
        await repo.GitAsync("add", "notes.txt");
        await repo.GitAsync("commit", "-q", "-m", "add notes");
        var firstCommitSha = (await repo.GitAsync("rev-parse", "HEAD")).Trim();

        repo.Write("extra.txt", "extra content\n");
        await repo.GitAsync("add", "extra.txt");
        await repo.GitAsync("commit", "-q", "-m", "add extra");
        var secondCommitSha = (await repo.GitAsync("rev-parse", "HEAD")).Trim();

        // ListCommits with baseRef returns only commits after main.
        var branchCommits = await git.ListCommitsAsync(repo.Path, limit: 15, baseRef: "main");
        Assert.Equal(2, branchCommits.Count);
        Assert.Equal(secondCommitSha, branchCommits[0].Sha);
        Assert.Equal("add extra", branchCommits[0].Subject);
        Assert.Equal("Test User", branchCommits[0].Author);
        Assert.True(branchCommits[0].CommittedAt > 0);
        Assert.False(branchCommits[0].IsMerge);
        Assert.Equal(firstCommitSha, branchCommits[1].Sha);

        // Dirty tree must be refused.
        repo.Write("extra.txt", "dirty\n");
        var dirty = await Assert.ThrowsAsync<GitOperationException>(() => git.RevertCommitAsync(repo.Path, secondCommitSha));
        Assert.Equal("dirty", dirty.Code);
        await repo.GitAsync("checkout", "--", "extra.txt");

        // Invalid and unknown SHAs must be rejected.
        var invalid = await Assert.ThrowsAsync<GitOperationException>(() => git.RevertCommitAsync(repo.Path, "not-a-sha!"));
        Assert.Equal("invalid_ref", invalid.Code);

        var unknown = await Assert.ThrowsAsync<GitOperationException>(() => git.RevertCommitAsync(repo.Path, "deadbeef1234567"));
        Assert.Equal("unknown_ref", unknown.Code);

        // Clean revert creates a new commit that removes extra.txt without rewriting history.
        var reverted = await git.RevertCommitAsync(repo.Path, secondCommitSha[..8]);
        Assert.Equal(secondCommitSha, reverted.RevertedSha);
        Assert.NotEqual(secondCommitSha, reverted.NewHeadSha);
        Assert.StartsWith("Revert", reverted.Summary, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(repo.Path, "extra.txt")));
        Assert.True(File.Exists(Path.Combine(repo.Path, "notes.txt")));

        var allAfter = await git.ListCommitsAsync(repo.Path, limit: 10, baseRef: "main");
        Assert.Equal(3, allAfter.Count);
        Assert.Equal(reverted.NewHeadSha, allAfter[0].Sha);
    }

    [Fact]
    public async Task RevertCommit_auto_aborts_on_conflict_and_refuses_merge_commits()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var git = CreateGit();

        // Commit 1 edits src/app.txt, commit 2 edits the same line -> reverting commit 1 conflicts!
        repo.Write("src/app.txt", "step 1\ntwo\nthree\n");
        await repo.GitAsync("add", "src/app.txt");
        await repo.GitAsync("commit", "-q", "-m", "step 1");
        var step1Sha = (await repo.GitAsync("rev-parse", "HEAD")).Trim();

        repo.Write("src/app.txt", "step 2\ntwo\nthree\n");
        await repo.GitAsync("add", "src/app.txt");
        await repo.GitAsync("commit", "-q", "-m", "step 2");
        var headBeforeConflict = (await repo.GitAsync("rev-parse", "HEAD")).Trim();

        var conflict = await Assert.ThrowsAsync<GitOperationException>(() => git.RevertCommitAsync(repo.Path, step1Sha));
        Assert.Equal("revert_conflict", conflict.Code);

        // Working tree stays 100% clean with no REVERT_HEAD.
        var status = await git.GetStatusAsync(repo.Path);
        Assert.True(status.IsClean);
        Assert.Equal(headBeforeConflict, status.HeadSha);
        Assert.False(File.Exists(Path.Combine(repo.Path, ".git", "REVERT_HEAD")));
        Assert.Equal("step 2\ntwo\nthree\n", await File.ReadAllTextAsync(Path.Combine(repo.Path, "src", "app.txt")));

        // Create a true merge commit (--no-ff) and verify it is flagged IsMerge == true and refused by RevertCommitAsync.
        await repo.GitAsync("switch", "-q", "-c", "side");
        repo.Write("side.txt", "side\n");
        await repo.GitAsync("add", "side.txt");
        await repo.GitAsync("commit", "-q", "-m", "side commit");
        await repo.GitAsync("switch", "-q", "main");
        await repo.GitAsync("merge", "--no-ff", "--no-edit", "side");
        var mergeSha = (await repo.GitAsync("rev-parse", "HEAD")).Trim();

        var commits = await git.ListCommitsAsync(repo.Path, limit: 5);
        Assert.Equal(mergeSha, commits[0].Sha);
        Assert.True(commits[0].IsMerge);

        var mergeErr = await Assert.ThrowsAsync<GitOperationException>(() => git.RevertCommitAsync(repo.Path, mergeSha));
        Assert.Equal("merge_commit_unsupported", mergeErr.Code);
    }

    // ================================================================ 5. HTTP Round-Trip (Workflow + Project Endpoints)

    [Fact]
    public async Task Workflow_git_lifecycle_endpoints_round_trip_preview_sync_commits_revert_and_merge_with_cleanup()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc, tickets: 2);
        WorkflowTests.Script(env.Claude,
            new
            {
                match = "Current step: Explain.",
                structured = new
                {
                    summary = "Ticket explained.",
                    acceptanceCriteria = Array.Empty<string>(),
                    questions = Array.Empty<string>(),
                },
            });

        // Start ticket 0 in worktree mode and wait for Explain to become idle.
        var started = await WorkflowTests.StartAsync(env, ticket: 0);
        var ticketId = env.Tickets[0];
        var workspace = started.GetProperty("workspacePath").GetString()!;
        var branch = started.GetProperty("branch").GetString()!;
        await WorkflowTests.WaitAsync(env, "explain/idle", ticket: 0);

        // 1. Add a commit on the ticket worktree.
        await File.WriteAllTextAsync(Path.Combine(workspace, "ticket-feature.txt"), "feature v1\n");
        await GitTestRepo.RunAsync(workspace, "add", "ticket-feature.txt");
        await GitTestRepo.RunAsync(workspace, "commit", "-q", "-m", "PROJ-1: implement feature");

        // 2. Advance main so sync has work to do.
        env.Repo.Write("main-sync.txt", "from main\n");
        await env.Repo.GitAsync("add", "main-sync.txt");
        await env.Repo.GitAsync("commit", "-q", "-m", "main advance");

        // 3. Sync ticket branch from base via HTTP endpoint (defaulting baseBranch to ticket's base branch).
        var synced = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/workflow/git/sync", new
        {
            strategy = "merge",
            fetchFirst = false,
        });
        Assert.Equal(branch, synced.GetProperty("branch").GetString());
        Assert.Equal("merge", synced.GetProperty("strategy").GetString());
        Assert.False(synced.GetProperty("alreadyUpToDate").GetBoolean());
        Assert.Equal("from main\n", await File.ReadAllTextAsync(Path.Combine(workspace, "main-sync.txt")));

        // 4. Add a second commit, inspect via /git/commits, and revert it via /git/revert.
        await File.WriteAllTextAsync(Path.Combine(workspace, "mistake.txt"), "oops\n");
        await GitTestRepo.RunAsync(workspace, "add", "mistake.txt");
        await GitTestRepo.RunAsync(workspace, "commit", "-q", "-m", "PROJ-1: temporary mistake");

        var commits = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}/workflow/git/commits?limit=10&base=main");
        Assert.True(commits.GetArrayLength() >= 2);
        var mistakeSha = commits[0].GetProperty("sha").GetString()!;
        Assert.Equal("PROJ-1: temporary mistake", commits[0].GetProperty("subject").GetString());

        var reverted = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/workflow/git/revert", new
        {
            sha = mistakeSha,
        });
        Assert.Equal(mistakeSha, reverted.GetProperty("revertedSha").GetString());
        Assert.False(File.Exists(Path.Combine(workspace, "mistake.txt")));
        Assert.True(File.Exists(Path.Combine(workspace, "ticket-feature.txt")));

        // 5. Preview merge via /git/merge/preview.
        var preview = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}/workflow/git/merge/preview");
        Assert.Equal(branch, preview.GetProperty("sourceBranch").GetString());
        Assert.Equal("main", preview.GetProperty("targetBranch").GetString());
        Assert.True(preview.GetProperty("canMerge").GetBoolean());
        Assert.False(preview.GetProperty("hasConflicts").GetBoolean());
        Assert.False(preview.GetProperty("alreadyUpToDate").GetBoolean());
        Assert.True(preview.GetProperty("aheadCommits").GetInt32() > 0);
        Assert.Equal(0, preview.GetProperty("conflictingFiles").GetArrayLength());

        // 6. Merge with cleanupAfterMerge = true, deleteBranch = true.
        var merged = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/workflow/git/merge", new
        {
            cleanupAfterMerge = true,
            deleteBranch = true,
        });
        Assert.Equal(branch, merged.GetProperty("sourceBranch").GetString());
        Assert.Equal("main", merged.GetProperty("targetBranch").GetString());
        var cleanup = merged.GetProperty("cleanup");
        Assert.Equal(JsonValueKind.Object, cleanup.ValueKind);
        Assert.True(cleanup.GetProperty("worktreeRemoved").GetBoolean());
        Assert.True(cleanup.GetProperty("branchDeleted").GetBoolean());
        Assert.Equal(branch, cleanup.GetProperty("deletedBranch").GetString());
        Assert.False(Directory.Exists(workspace));
        Assert.Equal("feature v1\n", await File.ReadAllTextAsync(Path.Combine(env.Repo.Path, "ticket-feature.txt")));
        Assert.DoesNotContain(branch, await env.Repo.GitAsync("branch"), StringComparison.Ordinal);

        // Workflow record reflects cleared workspace_path and branch.
        var afterWorkflow = await WorkflowTests.GetAsync(env, ticket: 0);
        Assert.Equal(JsonValueKind.Null, afterWorkflow.GetProperty("workspacePath").ValueKind);
        Assert.Equal(JsonValueKind.Null, afterWorkflow.GetProperty("branch").ValueKind);

        // 7. Backward compatibility: empty-body POST /git/merge (no Content-Type) keeps cleanup null, then standalone /git/cleanup works!
        var started2 = await WorkflowTests.StartAsync(env, ticket: 1);
        var ticketId2 = env.Tickets[1];
        var workspace2 = started2.GetProperty("workspacePath").GetString()!;
        var branch2 = started2.GetProperty("branch").GetString()!;
        await WorkflowTests.WaitAsync(env, "explain/idle", ticket: 1);

        await File.WriteAllTextAsync(Path.Combine(workspace2, "ticket2.txt"), "second\n");
        await GitTestRepo.RunAsync(workspace2, "add", "ticket2.txt");
        await GitTestRepo.RunAsync(workspace2, "commit", "-q", "-m", "PROJ-2: work");

        using (var client = env.Ctx.F.Client())
        using (var req = new HttpRequestMessage(HttpMethod.Post, $"/api/tickets/{ticketId2}/workflow/git/merge"))
        {
            req.Headers.Add("Cookie", env.Ctx.Cookie);
            req.Headers.Add("Origin", env.Ctx.F.Origin);
            req.Headers.Add(LocalSecurityMiddleware.CsrfHeader, env.Ctx.Csrf);
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var mergeNoBody = await res.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(branch2, mergeNoBody.GetProperty("sourceBranch").GetString());
            Assert.Equal(JsonValueKind.Null, mergeNoBody.GetProperty("cleanup").ValueKind);
        }

        Assert.True(Directory.Exists(workspace2));

        var standaloneCleanup = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId2}/workflow/git/cleanup", new
        {
            deleteBranch = true,
        });
        Assert.True(standaloneCleanup.GetProperty("worktreeRemoved").GetBoolean());
        Assert.True(standaloneCleanup.GetProperty("branchDeleted").GetBoolean());
        Assert.False(Directory.Exists(workspace2));
        Assert.DoesNotContain(branch2, await env.Repo.GitAsync("branch"), StringComparison.Ordinal);

        // 8. Project-level Git endpoints smoke check: merge/preview, sync, commits, revert, worktrees/cleanup, branches/delete.
        await env.Repo.GitAsync("switch", "-q", "-c", "proj-topic");
        env.Repo.Write("proj-topic.txt", "topic\n");
        await env.Repo.GitAsync("add", "proj-topic.txt");
        await env.Repo.GitAsync("commit", "-q", "-m", "project topic commit");

        var projectCommits = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/git/commits?limit=5");
        var topicSha = projectCommits[0].GetProperty("sha").GetString()!;
        Assert.Equal("project topic commit", projectCommits[0].GetProperty("subject").GetString());

        var projectRevert = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/git/revert", new
        {
            sha = topicSha,
        });
        Assert.Equal(topicSha, projectRevert.GetProperty("revertedSha").GetString());

        var projectSync = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/git/sync", new
        {
            baseBranch = "main",
            strategy = "merge",
            fetchFirst = false,
        });
        Assert.Equal("proj-topic", projectSync.GetProperty("branch").GetString());
        Assert.True(projectSync.GetProperty("alreadyUpToDate").GetBoolean());

        await env.Repo.GitAsync("switch", "-q", "main");
        var projPreview = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/git/merge/preview?source=proj-topic");
        Assert.True(projPreview.GetProperty("canMerge").GetBoolean());
        Assert.Equal(2, projPreview.GetProperty("aheadCommits").GetInt32());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/git/merge", new
        {
            sourceBranch = "proj-topic",
        });

        using (var client = env.Ctx.F.Client())
        using (var req = new HttpRequestMessage(HttpMethod.Post, $"/api/projects/{env.ProjectId}/git/branches/delete"))
        {
            req.Content = JsonContent.Create(new { branch = "proj-topic" });
            req.Headers.Add("Cookie", env.Ctx.Cookie);
            req.Headers.Add("Origin", env.Ctx.F.Origin);
            req.Headers.Add(LocalSecurityMiddleware.CsrfHeader, env.Ctx.Csrf);
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
        }

        Assert.DoesNotContain("proj-topic", await env.Repo.GitAsync("branch"), StringComparison.Ordinal);

        // Project-level worktrees/cleanup endpoint.
        var projWtCreated = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/git/worktrees", new
        {
            issueKey = "PROJ-99",
            title = "Project cleanup test",
            mode = "worktree",
            reuseExisting = false,
        });
        var projWtPath = projWtCreated.GetProperty("path").GetString()!;
        var projWtBranch = projWtCreated.GetProperty("branch").GetString()!;

        var projCleanup = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/git/worktrees/cleanup", new
        {
            path = projWtPath,
            branch = projWtBranch,
            deleteBranch = true,
        });
        Assert.True(projCleanup.GetProperty("worktreeRemoved").GetBoolean());
        Assert.True(projCleanup.GetProperty("branchDeleted").GetBoolean());
        Assert.False(Directory.Exists(projWtPath));
        Assert.DoesNotContain(projWtBranch, await env.Repo.GitAsync("branch"), StringComparison.Ordinal);
    }
}
