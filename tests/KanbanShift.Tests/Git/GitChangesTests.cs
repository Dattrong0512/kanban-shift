using System.Collections.Concurrent;
using System.Net;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Git;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Tests;

public sealed class GitChangesTests
{
    [Fact]
    public async Task GetChanges_current_mode_unifies_tracked_statuses_and_untracked_with_contents()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        repo.Write("staged-and-edited.txt", "base-1\nbase-2\n");
        repo.Write("to-delete.txt", "gone-1\ngone-2\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "seed files");

        // Unstaged modification
        repo.Write("src/app.txt", "one\nTWO\nthree\nfour\n");

        // Staged addition
        repo.Write("staged-add.txt", "alpha\nbeta\n");
        await repo.GitAsync("add", "staged-add.txt");

        // Staged + further unstaged modification
        repo.Write("staged-and-edited.txt", "base-1\nstaged-2\n");
        await repo.GitAsync("add", "staged-and-edited.txt");
        repo.Write("staged-and-edited.txt", "base-1\nstaged-2\nworktree-3\n");

        // Deleted tracked file
        File.Delete(Path.Combine(repo.Path, "to-delete.txt"));

        // Renamed tracked file
        await repo.GitAsync("mv", "README.md", "README-renamed.md");

        // Untracked file
        repo.Write("fresh.txt", "u1\nu2\nu3\n");

        var expectedHead = (await repo.GitAsync("rev-parse", "HEAD")).Trim();
        var cache = new WorkspaceGitCache();
        var diff = new GitDiffService(cache);

        var spawns = new ConcurrentBag<string>();
        WorkspaceChangesDto changes;
        using (GitRunner.TrackSpawns((_, args) => spawns.Add(string.Join(' ', args))))
        {
            changes = await diff.GetChangesAsync(repo.Path, DiffMode.Current, null);
        }

        Assert.Equal(DiffMode.Current, changes.Mode);
        Assert.Equal("HEAD", changes.BaseRef);
        Assert.Null(changes.MergeBaseSha);
        Assert.Equal(expectedHead, changes.HeadSha);
        Assert.Equal(6, changes.TotalFiles);
        Assert.Equal(6, changes.Files.Count);
        Assert.Equal(GitDiffService.MaxBatchContentBytes, changes.ContentBudgetBytes);
        Assert.True(changes.ContentUsedBytes > 0);
        Assert.True(changes.ContentUsedBytes <= changes.ContentBudgetBytes);

        // Zero N+1: at most 1 cat-file --batch across all tracked blobs.
        Assert.Single(spawns, s => s.StartsWith("cat-file --batch", StringComparison.Ordinal));
        Assert.Single(spawns, s => s.StartsWith("diff --numstat", StringComparison.Ordinal));
        Assert.Single(spawns, s => s.StartsWith("diff --name-status", StringComparison.Ordinal));

        var modified = Assert.Single(changes.Files, f => f.Path == "src/app.txt");
        Assert.Equal("modified", modified.Status);
        Assert.Equal(FileDiffKind.File, modified.Kind);
        Assert.False(modified.Untracked);
        Assert.False(modified.Staged);
        Assert.True(modified.Unstaged);
        Assert.Equal((2, 1), (modified.Additions, modified.Deletions));
        Assert.Equal("one\ntwo\nthree\n", modified.OldContent);
        Assert.Equal("one\nTWO\nthree\nfour\n", modified.NewContent);
        Assert.Null(modified.Patch);

        var added = Assert.Single(changes.Files, f => f.Path == "staged-add.txt");
        Assert.Equal("added", added.Status);
        Assert.False(added.Untracked);
        Assert.True(added.Staged);
        Assert.False(added.Unstaged);
        Assert.Equal((2, 0), (added.Additions, added.Deletions));
        Assert.Null(added.OldContent);
        Assert.Equal("alpha\nbeta\n", added.NewContent);

        var both = Assert.Single(changes.Files, f => f.Path == "staged-and-edited.txt");
        Assert.Equal("modified", both.Status);
        Assert.True(both.Staged);
        Assert.True(both.Unstaged);
        Assert.Equal("base-1\nbase-2\n", both.OldContent);
        Assert.Equal("base-1\nstaged-2\nworktree-3\n", both.NewContent);

        var deleted = Assert.Single(changes.Files, f => f.Path == "to-delete.txt");
        Assert.Equal("deleted", deleted.Status);
        Assert.False(deleted.Untracked);
        Assert.False(deleted.Staged);
        Assert.True(deleted.Unstaged);
        Assert.Equal((0, 2), (deleted.Additions, deleted.Deletions));
        Assert.Equal("gone-1\ngone-2\n", deleted.OldContent);
        Assert.Null(deleted.NewContent);

        var renamed = Assert.Single(changes.Files, f => f.Path == "README-renamed.md");
        Assert.Equal("renamed", renamed.Status);
        Assert.Equal("README.md", renamed.OldPath);
        Assert.True(renamed.Staged);
        Assert.False(renamed.Unstaged);
        Assert.Equal("# test\n", renamed.OldContent);
        Assert.Equal("# test\n", renamed.NewContent);

        var untracked = Assert.Single(changes.Files, f => f.Path == "fresh.txt");
        Assert.Equal("untracked", untracked.Status);
        Assert.True(untracked.Untracked);
        Assert.False(untracked.Staged);
        Assert.False(untracked.Unstaged);
        Assert.Equal((3, 0), (untracked.Additions, untracked.Deletions));
        Assert.Null(untracked.OldContent);
        Assert.Equal("u1\nu2\nu3\n", untracked.NewContent);

        Assert.Equal(changes.Files.Sum(f => f.Additions), changes.TotalAdditions);
        Assert.Equal(changes.Files.Sum(f => f.Deletions), changes.TotalDeletions);
    }

    [Fact]
    public async Task GetChanges_uses_constant_git_subprocess_count_across_many_files()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);

        for (var i = 0; i < 25; i++)
        {
            repo.Write($"tracked/file-{i:D2}.txt", $"initial-{i}\nline-2\n");
        }

        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "add 25 tracked files");

        for (var i = 0; i < 25; i++)
        {
            repo.Write($"tracked/file-{i:D2}.txt", $"initial-{i}\nupdated-{i}\n");
        }

        for (var i = 0; i < 10; i++)
        {
            repo.Write($"untracked/new-{i:D2}.txt", $"fresh-{i}\nsecond-{i}\n");
        }

        var cache = new WorkspaceGitCache();
        var git = new GitService(new SecretRedactor(), cache);
        var diff = new GitDiffService(cache);

        // Cold run for 35 changed files must spawn <= 5 git processes total (O(1), never O(N)).
        var coldSpawns = new ConcurrentBag<string>();
        WorkspaceChangesDto coldResult;
        using (GitRunner.TrackSpawns((_, args) => coldSpawns.Add(string.Join(' ', args))))
        {
            coldResult = await diff.GetChangesAsync(repo.Path, DiffMode.Current, null);
        }

        Assert.Equal(35, coldResult.TotalFiles);
        Assert.True(coldSpawns.Count <= 5, $"Expected <= 5 cold git spawns for 35 files, got {coldSpawns.Count}: {string.Join("; ", coldSpawns)}");
        Assert.Single(coldSpawns, s => s.StartsWith("cat-file --batch", StringComparison.Ordinal));
        Assert.All(coldResult.Files, f => Assert.NotNull(f.NewContent));
        Assert.All(coldResult.Files.Where(f => !f.Untracked), f => Assert.NotNull(f.OldContent));

        // Warm run (after GetStatusAsync primes head, status flags, and untracked set) must spawn <= 3 git processes.
        cache.Invalidate(repo.Path);
        _ = await git.GetStatusAsync(repo.Path);

        var warmSpawns = new ConcurrentBag<string>();
        WorkspaceChangesDto warmResult;
        using (GitRunner.TrackSpawns((_, args) => warmSpawns.Add(string.Join(' ', args))))
        {
            warmResult = await diff.GetChangesAsync(repo.Path, DiffMode.Current, null);
        }

        Assert.Equal(35, warmResult.TotalFiles);
        Assert.True(warmSpawns.Count <= 3, $"Expected <= 3 warm git spawns for 35 files, got {warmSpawns.Count}: {string.Join("; ", warmSpawns)}");
        Assert.Single(warmSpawns, s => s.StartsWith("cat-file --batch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetChanges_base_mode_diffs_against_merge_base_and_includes_committed_and_untracked()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        await repo.GitAsync("switch", "-q", "-c", "feature/changes");
        repo.Write("feature-committed.txt", "branch line 1\nbranch line 2\n");
        repo.Write("src/app.txt", "one\nBRANCH\nthree\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "feature commit");

        await repo.GitAsync("switch", "-q", "main");
        repo.Write("main-only.txt", "main moved forward\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "main commit");

        await repo.GitAsync("switch", "-q", "feature/changes");
        repo.Write("working-untracked.txt", "wip\n");

        var expectedMergeBase = (await repo.GitAsync("merge-base", "main", "HEAD")).Trim();
        var diff = new GitDiffService();
        var changes = await diff.GetChangesAsync(repo.Path, DiffMode.Base, "main");

        Assert.Equal(DiffMode.Base, changes.Mode);
        Assert.Equal("main", changes.BaseRef);
        Assert.Equal(expectedMergeBase, changes.MergeBaseSha);
        Assert.DoesNotContain(changes.Files, f => f.Path == "main-only.txt");

        var committed = Assert.Single(changes.Files, f => f.Path == "feature-committed.txt");
        Assert.Equal("added", committed.Status);
        Assert.False(committed.Staged);
        Assert.False(committed.Unstaged);
        Assert.False(committed.Untracked);
        Assert.Null(committed.OldContent);
        Assert.Equal("branch line 1\nbranch line 2\n", committed.NewContent);

        var modified = Assert.Single(changes.Files, f => f.Path == "src/app.txt");
        Assert.Equal("modified", modified.Status);
        Assert.Equal("one\ntwo\nthree\n", modified.OldContent);
        Assert.Equal("one\nBRANCH\nthree\n", modified.NewContent);

        var untracked = Assert.Single(changes.Files, f => f.Path == "working-untracked.txt");
        Assert.Equal("untracked", untracked.Status);
        Assert.True(untracked.Untracked);
        Assert.Equal("wip\n", untracked.NewContent);
    }

    [Fact]
    public async Task GetChanges_handles_binary_nested_repo_and_includeContent_false()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        File.WriteAllBytes(Path.Combine(repo.Path, "tracked.bin"), [1, 2, 0, 3, 4]);
        await repo.GitAsync("add", "tracked.bin");
        await repo.GitAsync("commit", "-q", "-m", "add binary");

        File.WriteAllBytes(Path.Combine(repo.Path, "tracked.bin"), [1, 2, 0, 9, 9, 9]);
        File.WriteAllBytes(Path.Combine(repo.Path, "untracked.bin"), [0, 1, 2, 3]);
        repo.Write("src/app.txt", "one\nTWO\nthree\n");
        repo.Write("notes.txt", "n1\nn2\n");

        var nested = Path.Combine(repo.Path, "nested-repo");
        Directory.CreateDirectory(nested);
        await GitTestRepo.RunAsync(nested, "init", "-q", "-b", "main");
        await GitTestRepo.ConfigureIdentityAsync(nested);
        File.WriteAllText(Path.Combine(nested, "README.md"), "nested\n");
        await GitTestRepo.RunAsync(nested, "add", "README.md");
        await GitTestRepo.RunAsync(nested, "commit", "-q", "-m", "nested init");

        var diff = new GitDiffService();
        var full = await diff.GetChangesAsync(repo.Path, DiffMode.Current, null, includeContent: true);

        var trackedBin = Assert.Single(full.Files, f => f.Path == "tracked.bin");
        Assert.True(trackedBin.Binary);
        Assert.False(trackedBin.ContentOmitted);
        Assert.Null(trackedBin.OldContent);
        Assert.Null(trackedBin.NewContent);

        var untrackedBin = Assert.Single(full.Files, f => f.Path == "untracked.bin");
        Assert.True(untrackedBin.Binary);
        Assert.True(untrackedBin.Untracked);
        Assert.False(untrackedBin.ContentOmitted);
        Assert.Equal(0, untrackedBin.Additions);
        Assert.Null(untrackedBin.NewContent);

        var nestedEntry = Assert.Single(full.Files, f => f.Path == "nested-repo");
        Assert.Equal(FileDiffKind.NestedRepository, nestedEntry.Kind);
        Assert.False(nestedEntry.ContentOmitted);
        Assert.Null(nestedEntry.NewContent);

        // includeContent=false must omit text contents while keeping exact line stats and spawning zero cat-file processes.
        var spawns = new ConcurrentBag<string>();
        WorkspaceChangesDto statsOnly;
        using (GitRunner.TrackSpawns((_, args) => spawns.Add(string.Join(' ', args))))
        {
            statsOnly = await diff.GetChangesAsync(repo.Path, DiffMode.Current, null, includeContent: false);
        }

        Assert.DoesNotContain(spawns, s => s.StartsWith("cat-file", StringComparison.Ordinal));
        Assert.Equal(0, statsOnly.ContentUsedBytes);

        var appStats = Assert.Single(statsOnly.Files, f => f.Path == "src/app.txt");
        Assert.True(appStats.ContentOmitted);
        Assert.Null(appStats.OldContent);
        Assert.Null(appStats.NewContent);
        Assert.Equal((1, 1), (appStats.Additions, appStats.Deletions));

        var notesStats = Assert.Single(statsOnly.Files, f => f.Path == "notes.txt");
        Assert.True(notesStats.ContentOmitted);
        Assert.Null(notesStats.NewContent);
        Assert.Equal(2, notesStats.Additions);
    }

    [Fact]
    public async Task GetChanges_enforces_8MB_batch_budget_512KB_file_cap_paths_filter_and_force()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);

        // 20 files of ~480 KB each (~9.6 MB total > 8 MB budget, each <= 512 KB per-file cap).
        var line48 = new string('a', 47) + "\n";
        var body480Kb = string.Concat(Enumerable.Repeat(line48, 10_000)); // 480,000 bytes, 10,000 lines
        for (var i = 0; i < 20; i++)
        {
            repo.Write($"batch/f-{i:D2}.txt", body480Kb);
        }

        // One file exceeding 512 KB inline cap (~600 KB) and one exceeding 2 MB forced cap (~2.4 MB).
        var body600Kb = string.Concat(Enumerable.Repeat(line48, 12_500)); // 600,000 bytes, 12,500 lines
        var body2400Kb = string.Concat(Enumerable.Repeat(line48, 50_000)); // 2,400,000 bytes, 50,000 lines
        repo.Write("oversize/medium-600kb.txt", body600Kb);
        repo.Write("oversize/giant-2400kb.txt", body2400Kb);

        var diff = new GitDiffService();
        var full = await diff.GetChangesAsync(repo.Path, DiffMode.Current, null);

        Assert.Equal(22, full.TotalFiles);
        Assert.Equal(GitDiffService.MaxBatchContentBytes, full.ContentBudgetBytes);
        Assert.True(full.ContentUsedBytes <= GitDiffService.MaxBatchContentBytes);
        Assert.True(full.ContentUsedBytes > 7L * 1024 * 1024, $"Expected near-full 8MB utilization, got {full.ContentUsedBytes}");

        var batchFiles = full.Files.Where(f => f.Path.StartsWith("batch/", StringComparison.Ordinal)).ToList();
        Assert.Contains(batchFiles, f => !f.ContentOmitted && f.NewContent is not null);
        var overflowFiles = batchFiles.Where(f => f.ContentOmitted).ToList();
        Assert.NotEmpty(overflowFiles);
        Assert.All(overflowFiles, f =>
        {
            Assert.False(f.TooLarge);
            Assert.Null(f.NewContent);
            Assert.Equal(10_000, f.Additions);
        });

        var medium = Assert.Single(full.Files, f => f.Path == "oversize/medium-600kb.txt");
        Assert.True(medium.TooLarge);
        Assert.True(medium.ContentOmitted);
        Assert.Null(medium.NewContent);
        Assert.Equal(12_500, medium.Additions);

        var giant = Assert.Single(full.Files, f => f.Path == "oversize/giant-2400kb.txt");
        Assert.True(giant.TooLarge);
        Assert.True(giant.ContentOmitted);
        Assert.Null(giant.NewContent);
        Assert.Equal(50_000, giant.Additions);

        // Exact totals across all 22 files including omitted ones.
        Assert.Equal((20 * 10_000) + 12_500 + 50_000, full.TotalAdditions);

        // Incremental ?paths= loads an 8MB-overflowed file cleanly without needing force.
        var targetOverflow = overflowFiles[0].Path;
        var incremental = await diff.GetChangesAsync(repo.Path, DiffMode.Current, null, paths: [targetOverflow, "nonexistent-clean.txt"]);
        var loadedOverflow = Assert.Single(incremental.Files);
        Assert.Equal(targetOverflow, loadedOverflow.Path);
        Assert.False(loadedOverflow.ContentOmitted);
        Assert.False(loadedOverflow.TooLarge);
        Assert.Equal(body480Kb, loadedOverflow.NewContent);

        // force=true loads a single > 512 KB file up to 2 MB, and still caps > 2 MB files.
        var forcedMedium = await diff.GetChangesAsync(repo.Path, DiffMode.Current, null, paths: ["oversize/medium-600kb.txt"], force: true);
        var forcedMediumFile = Assert.Single(forcedMedium.Files);
        Assert.False(forcedMediumFile.TooLarge);
        Assert.False(forcedMediumFile.ContentOmitted);
        Assert.Equal(body600Kb, forcedMediumFile.NewContent);

        var forcedGiant = await diff.GetChangesAsync(repo.Path, DiffMode.Current, null, paths: ["oversize/giant-2400kb.txt"], force: true);
        var forcedGiantFile = Assert.Single(forcedGiant.Files);
        Assert.True(forcedGiantFile.TooLarge);
        Assert.True(forcedGiantFile.ContentOmitted);
        Assert.Null(forcedGiantFile.NewContent);
    }

    [Fact]
    public async Task GetChanges_enforces_path_containment_and_never_reads_gitignored_files()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        repo.Write(".gitignore", ".env\n");
        await repo.GitAsync("add", ".gitignore");
        await repo.GitAsync("commit", "-q", "-m", "ignore env");
        repo.Write(".env", "SECRET_API_KEY=do-not-leak\n");

        var diff = new GitDiffService();

        foreach (var badPath in new[] { "../outside.txt", @"C:\Windows\win.ini", "--all" })
        {
            var ex = await Assert.ThrowsAsync<GitOperationException>(() =>
                diff.GetChangesAsync(repo.Path, DiffMode.Current, null, paths: [badPath]));
            Assert.Equal("invalid_path", ex.Code);
        }

        // Ignored .env must never be returned even when requested explicitly with force=true.
        var ignoredResult = await diff.GetChangesAsync(repo.Path, DiffMode.Current, null, paths: [".env"], force: true);
        Assert.Empty(ignoredResult.Files);
        Assert.Equal(0, ignoredResult.TotalFiles);
    }

    [Fact]
    public async Task GetChanges_handles_empty_repository_without_commits_and_merge_conflicts()
    {
        // 1. Repository with zero commits diffs against the empty tree without spawning cat-file.
        using var emptyDir = new TempDir();
        await GitTestRepo.RunAsync(emptyDir.Path, "init", "-q", "-b", "main");
        await GitTestRepo.ConfigureIdentityAsync(emptyDir.Path);
        File.WriteAllText(Path.Combine(emptyDir.Path, "staged.txt"), "s1\ns2\n");
        await GitTestRepo.RunAsync(emptyDir.Path, "add", "staged.txt");
        File.WriteAllText(Path.Combine(emptyDir.Path, "untracked.txt"), "u1\n");

        var emptySpawns = new ConcurrentBag<string>();
        WorkspaceChangesDto emptyChanges;
        using (GitRunner.TrackSpawns((_, args) => emptySpawns.Add(string.Join(' ', args))))
        {
            emptyChanges = await new GitDiffService().GetChangesAsync(emptyDir.Path, DiffMode.Current, null);
        }

        Assert.Null(emptyChanges.HeadSha);
        Assert.DoesNotContain(emptySpawns, s => s.StartsWith("cat-file", StringComparison.Ordinal));
        Assert.Equal(2, emptyChanges.TotalFiles);
        var staged = Assert.Single(emptyChanges.Files, f => f.Path == "staged.txt");
        Assert.Equal("added", staged.Status);
        Assert.True(staged.Staged);
        Assert.Null(staged.OldContent);
        Assert.Equal("s1\ns2\n", staged.NewContent);

        // 2. Real merge conflict reports status="conflicted".
        using var conflictRepo = await GitTestRepo.CreateAsync(withRemote: false);
        await conflictRepo.GitAsync("switch", "-q", "-c", "side");
        conflictRepo.Write("src/app.txt", "one\nSIDE\nthree\n");
        await conflictRepo.GitAsync("commit", "-q", "-am", "side change");

        await conflictRepo.GitAsync("switch", "-q", "main");
        conflictRepo.Write("src/app.txt", "one\nMAIN\nthree\n");
        await conflictRepo.GitAsync("commit", "-q", "-am", "main change");

        var mergeResult = await GitRunner.RunAsync(conflictRepo.Path, ["merge", "side"]);
        Assert.False(mergeResult.Ok);

        var conflictedChanges = await new GitDiffService().GetChangesAsync(conflictRepo.Path, DiffMode.Current, null);
        var conflictFile = Assert.Single(conflictedChanges.Files, f => f.Path == "src/app.txt");
        Assert.Equal("conflicted", conflictFile.Status);
        Assert.False(conflictFile.Staged);
        Assert.False(conflictFile.Unstaged);
        Assert.Contains("<<<<<<<", conflictFile.NewContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Project_and_ticket_git_changes_endpoints_return_batched_dto_and_preserve_legacy_diff()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        WorkflowTests.Script(env.Claude,
            new
            {
                match = "Current step: Explain.",
                structured = new
                {
                    summary = "Ready to inspect changes.",
                    acceptanceCriteria = Array.Empty<string>(),
                    questions = Array.Empty<string>(),
                },
            });

        // 1. Project endpoint: /api/projects/{projectId}/git/changes
        env.Repo.Write("src/app.txt", "one\nPROJECT-EDIT\nthree\n");
        env.Repo.Write("proj-new.txt", "p1\np2\n");

        var projectChanges = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/git/changes?mode=current&includeContent=true");
        Assert.Equal("current", projectChanges.GetProperty("mode").GetString());
        Assert.Equal("HEAD", projectChanges.GetProperty("baseRef").GetString());
        Assert.Equal(2, projectChanges.GetProperty("totalFiles").GetInt32());
        Assert.Equal(3, projectChanges.GetProperty("totalAdditions").GetInt32());
        Assert.Equal(1, projectChanges.GetProperty("totalDeletions").GetInt32());
        Assert.Equal(GitDiffService.MaxBatchContentBytes, projectChanges.GetProperty("contentBudgetBytes").GetInt64());
        Assert.True(projectChanges.GetProperty("contentUsedBytes").GetInt64() > 0);

        var projFiles = projectChanges.GetProperty("files").EnumerateArray().ToList();
        var projApp = Assert.Single(projFiles, f => f.GetProperty("path").GetString() == "src/app.txt");
        Assert.Equal("modified", projApp.GetProperty("status").GetString());
        Assert.Equal("file", projApp.GetProperty("kind").GetString());
        Assert.Equal("one\ntwo\nthree\n", projApp.GetProperty("oldContent").GetString());
        Assert.Equal("one\nPROJECT-EDIT\nthree\n", projApp.GetProperty("newContent").GetString());

        var projFiltered = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/git/changes?mode=current&paths=proj-new.txt");
        Assert.Equal(1, projFiltered.GetProperty("totalFiles").GetInt32());
        Assert.Equal("untracked", projFiltered.GetProperty("files")[0].GetProperty("status").GetString());

        var projBadPath = await env.Ctx.JsonAsync(
            HttpMethod.Get,
            $"/api/projects/{env.ProjectId}/git/changes?paths=..%2Fsecret.txt",
            expected: HttpStatusCode.BadRequest);
        Assert.Equal("invalid_path", projBadPath.GetProperty("code").GetString());

        // Legacy /git/diff stays backward-compatible.
        var legacyProjectDiff = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/git/diff?mode=current");
        Assert.Single(legacyProjectDiff.GetProperty("files").EnumerateArray());

        // 2. Ticket endpoint: /api/tickets/{ticketId}/workflow/git/changes
        var started = await WorkflowTests.StartAsync(env);
        var worktreePath = started.GetProperty("workspacePath").GetString()!;
        await WorkflowTests.WaitAsync(env, "explain/idle");

        File.WriteAllText(Path.Combine(worktreePath, "src", "app.txt"), "one\nTICKET-EDIT\nthree\n");
        File.WriteAllText(Path.Combine(worktreePath, "ticket-added.txt"), "t1\nt2\nt3\n");
        await GitTestRepo.RunAsync(worktreePath, "add", "ticket-added.txt");
        File.WriteAllText(Path.Combine(worktreePath, "ticket-untracked.txt"), "u1\n");

        var ticketId = env.Tickets[0];
        var ticketChanges = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}/workflow/git/changes?mode=base&includeContent=true");
        Assert.Equal("base", ticketChanges.GetProperty("mode").GetString());
        Assert.Equal("main", ticketChanges.GetProperty("baseRef").GetString());
        Assert.False(string.IsNullOrWhiteSpace(ticketChanges.GetProperty("mergeBaseSha").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(ticketChanges.GetProperty("headSha").GetString()));
        Assert.Equal(3, ticketChanges.GetProperty("totalFiles").GetInt32());

        var ticketFiles = ticketChanges.GetProperty("files").EnumerateArray().ToList();
        var ticketModified = Assert.Single(ticketFiles, f => f.GetProperty("path").GetString() == "src/app.txt");
        Assert.Equal("modified", ticketModified.GetProperty("status").GetString());
        Assert.Equal("one\ntwo\nthree\n", ticketModified.GetProperty("oldContent").GetString());
        Assert.Equal("one\nTICKET-EDIT\nthree\n", ticketModified.GetProperty("newContent").GetString());
        Assert.False(ticketModified.GetProperty("staged").GetBoolean());
        Assert.True(ticketModified.GetProperty("unstaged").GetBoolean());

        var ticketStaged = Assert.Single(ticketFiles, f => f.GetProperty("path").GetString() == "ticket-added.txt");
        Assert.Equal("added", ticketStaged.GetProperty("status").GetString());
        Assert.True(ticketStaged.GetProperty("staged").GetBoolean());
        Assert.False(ticketStaged.GetProperty("unstaged").GetBoolean());

        var ticketUntracked = Assert.Single(ticketFiles, f => f.GetProperty("path").GetString() == "ticket-untracked.txt");
        Assert.Equal("untracked", ticketUntracked.GetProperty("status").GetString());
        Assert.True(ticketUntracked.GetProperty("untracked").GetBoolean());

        // Incremental ?paths=a&paths=b on ticket endpoint
        var ticketFiltered = await env.Ctx.JsonAsync(
            HttpMethod.Get,
            $"/api/tickets/{ticketId}/workflow/git/changes?mode=current&paths=src%2Fapp.txt&paths=ticket-untracked.txt");
        Assert.Equal(2, ticketFiltered.GetProperty("totalFiles").GetInt32());
        Assert.Equal(
            ["src/app.txt", "ticket-untracked.txt"],
            ticketFiltered.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("path").GetString()).ToArray());

        // Path traversal on ticket endpoint returns 400 invalid_path
        var ticketBadPath = await env.Ctx.JsonAsync(
            HttpMethod.Get,
            $"/api/tickets/{ticketId}/workflow/git/changes?paths=..%2Fescape.txt",
            expected: HttpStatusCode.BadRequest);
        Assert.Equal("invalid_path", ticketBadPath.GetProperty("code").GetString());

        // Legacy /workflow/git/diff and /workflow/diff remain intact.
        var legacyTicketSummary = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}/workflow/git/diff?mode=current");
        Assert.Equal(2, legacyTicketSummary.GetProperty("files").GetArrayLength());

        var legacyTicketFile = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}/workflow/diff?path=ticket-untracked.txt");
        Assert.True(legacyTicketFile.GetProperty("untracked").GetBoolean());
    }

    [Fact]
    public async Task CatFileBatch_wraps_truncated_stream_io_exception_as_diff_failed()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var cmdExe = Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe";
        var fakeHeader = new string('a', 40) + " blob 100";

        var ex = await Assert.ThrowsAsync<GitOperationException>(() => GitRunner.CatFileBatchCoreAsync(
            cmdExe,
            ["/c", "echo " + fakeHeader],
            observerArgs: null,
            repo.Path,
            ["HEAD:README.md"],
            ct: TestContext.Current.CancellationToken));

        Assert.Equal("diff_failed", ex.Code);
    }

    [Fact]
    public async Task GetChanges_enforces_aggregate_untracked_stats_byte_budget()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);

        // 6 untracked files of 2,000,000 bytes each (12 MB total > 8 MB MaxUntrackedStatsBudgetBytes).
        var line100 = new string('x', 99) + "\n";
        var body2Mb = string.Concat(Enumerable.Repeat(line100, 20_000));
        for (var i = 0; i < 6; i++)
        {
            repo.Write($"logs/untracked-{i:D2}.log", body2Mb);
        }

        var diff = new GitDiffService();
        var statsOnly = await diff.GetChangesAsync(
            repo.Path,
            DiffMode.Current,
            null,
            includeContent: false,
            ct: TestContext.Current.CancellationToken);

        Assert.Equal(6, statsOnly.TotalFiles);
        Assert.Equal(0, statsOnly.ContentUsedBytes);
        Assert.All(statsOnly.Files, f =>
        {
            Assert.True(f.Untracked);
            Assert.True(f.TooLarge);
            Assert.True(f.ContentOmitted);
            Assert.Null(f.NewContent);
        });

        // First 4 files (8,000,000 <= 8,388,608 bytes) are line-counted; remaining 2 files stop at the budget (0 disk reads).
        var counted = statsOnly.Files.Where(f => f.Additions == 20_000).ToList();
        var skipped = statsOnly.Files.Where(f => f.Additions == 0).ToList();
        Assert.Equal(4, counted.Count);
        Assert.Equal(2, skipped.Count);
    }
}
