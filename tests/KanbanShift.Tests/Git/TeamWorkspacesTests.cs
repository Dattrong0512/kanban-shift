using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Git;
using KanbanShift.Modules.Git.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanShift.Tests;

/// <summary>D38: Git for an agent team, on real repositories.</summary>
public class TeamWorkspacesTests
{
    private const string Run = "01JTEAM000000000000000AB12";
    private const string App = "src/app.txt";

    [Fact]
    public async Task Snapshot_has_every_visible_file_and_changes_nothing()
    {
        using var t = await Team.CreateAsync();
        t.Write(".gitignore", "*.log\n");
        t.Write("Übersicht 中文.txt", "new\n");
        t.Write("debug.log", "ignored\n");
        t.Write("staged.txt", "staged\n");
        await t.GitAsync("add", "staged.txt");
        File.Delete(t.File("README.md"));
        var before = await t.StateAsync();

        var snapshot = await t.Git.SnapshotAsync(t.Path, Run);

        Assert.Equal(before, await t.StateAsync());
        Assert.Equal(snapshot.Tree, (await t.GitAsync("rev-parse", snapshot.Commit + "^{tree}")).Trim());
        Assert.Equal(snapshot.Tree, (await new FingerprintService(TimeProvider.System).ComputeAsync(t.Path)).Tree);
        var files = (await t.GitAsync("-c", "core.quotepath=false", "ls-tree", "-r", "--name-only", snapshot.Commit)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal([".gitignore", "src/app.txt", "staged.txt", "Übersicht 中文.txt"], files.Order(StringComparer.Ordinal));
        Assert.Equal("KanbanShift kanbanshift@localhost", (await t.GitAsync("log", "-1", "--format=%an %ce", snapshot.Commit)).Trim());
    }

    [Fact]
    public async Task Snapshot_works_without_a_commit()
    {
        using var dir = new TempDir();
        await GitTestRepo.RunAsync(dir.Path, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(dir.Path, "a.txt"), "a\n");
        using var git = Team.NewGit();
        var snapshot = await git.SnapshotAsync(dir.Path, Run);
        Assert.Equal("a.txt", (await GitTestRepo.RunAsync(dir.Path, "ls-tree", "--name-only", snapshot.Commit)).Trim());
        Clear(dir.Path);
    }

    [Fact]
    public async Task Work_of_several_agents_becomes_one_change()
    {
        using var t = await Team.CreateAsync();
        t.Write("old name.txt", string.Join('\n', Enumerable.Range(1, 30)));
        t.Write("gone.txt", "gone\n");
        t.Write("image.bin", "a\0b");
        await t.GitAsync("add", "-A");
        await t.GitAsync("commit", "-q", "-m", "more");
        t.Write("notes.txt", "uncommitted\n");
        var snapshot = await t.Git.SnapshotAsync(t.Path, Run);
        var folders = await Task.WhenAll(Enumerable.Range(1, 3).Select(n => t.Git.CreateWorkerAsync(t.Path, Run, n, snapshot.Commit)));
        Assert.Equal(3, folders.Distinct().Count());
        Assert.All(folders, f => Assert.Equal("uncommitted\n", File.ReadAllText(Path.Combine(f, "notes.txt"))));

        File.WriteAllText(Path.Combine(folders[0], App), "ONE\ntwo\nthree\n");
        File.WriteAllBytes(Path.Combine(folders[0], "image.bin"), [0, 1, 2, 255]);
        File.Move(Path.Combine(folders[1], "old name.txt"), Path.Combine(folders[1], "new name.txt"));
        File.Delete(Path.Combine(folders[1], "gone.txt"));
        Directory.CreateDirectory(Path.Combine(folders[2], "Grüße"));
        File.WriteAllText(Path.Combine(folders[2], "Grüße", "ünï 文.txt"), "text\n");
        // An agent that commits must not lose its work.
        await GitTestRepo.RunAsync(folders[2], "add", "-A");
        await GitTestRepo.RunAsync(folders[2], "commit", "-q", "-m", "mine");
        // The user works on the same file meanwhile, and on another one.
        t.Write(App, "one\ntwo\nthree\nfour\n");
        t.Write("mine.txt", "mine\n");

        var results = await Task.WhenAll(folders.Select((f, i) => t.Git.CaptureAsync(f, Run, i + 1, snapshot.Commit)));
        Assert.Equal(["image.bin", App], results[0].Files);
        Assert.Equal(["gone.txt", "new name.txt", "old name.txt"], results[1].Files);
        var before = await t.StateAsync();
        var merge = await t.Git.IntegrateAsync(t.Path, Run, snapshot.Commit, [.. results.Select(r => r.Commit)]);

        Assert.Empty(merge.Conflicts);
        Assert.Equal(["Grüße/ünï 文.txt", "gone.txt", "image.bin", "new name.txt", "old name.txt", App], merge.Files);
        Assert.Equal("ONE\ntwo\nthree\nfour\n", t.Read(App));
        Assert.Equal([0, 1, 2, 255], File.ReadAllBytes(t.File("image.bin")));
        Assert.Equal("text\n", t.Read("Grüße/ünï 文.txt"));
        Assert.Equal("mine\n", t.Read("mine.txt"));
        Assert.True(File.Exists(t.File("new name.txt")));
        Assert.False(File.Exists(t.File("old name.txt")) || File.Exists(t.File("gone.txt")));
        Assert.Equal(before.Index, (await t.StateAsync()).Index);
        Assert.Equal(before.Head, (await t.StateAsync()).Head);

        // The same call after a crash adds nothing twice.
        File.WriteAllText(t.File("image.bin"), "a\0b");
        var again = await t.Git.IntegrateAsync(t.Path, Run, snapshot.Commit, [.. results.Select(r => r.Commit)]);
        Assert.Equal(merge.Files, again.Files);
        Assert.Equal([0, 1, 2, 255], File.ReadAllBytes(t.File("image.bin")));
        Assert.Equal("ONE\ntwo\nthree\nfour\n", t.Read(App));

        await t.Git.RemoveAsync(t.Path, Run, keepResults: true);
        Assert.All(folders, f => Assert.False(Directory.Exists(f)));
        Assert.Contains("worker-1", await t.RefsAsync());
        await t.Git.RemoveAsync(t.Path, Run, keepResults: false);
        Assert.Equal("", await t.RefsAsync());
        Assert.Single((await t.GitAsync("worktree", "list")).Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task Conflicts_are_named_and_markers_are_found_until_they_are_gone()
    {
        using var t = await Team.CreateAsync();
        t.Write("data.bin", "a\0b");
        t.Write("both.txt", "text\n");
        // Text that only looks like a conflict.
        t.Write("doc.md", "<<<<<<< HEAD\nexample\n");
        await t.GitAsync("config", "merge.conflictStyle", "diff3");
        var (snapshot, results) = await t.WorkAsync(
            f =>
            {
                File.WriteAllText(Path.Combine(f, App), "one\nfirst\nthree\n");
                File.WriteAllBytes(Path.Combine(f, "data.bin"), [0, 1]);
                File.Delete(Path.Combine(f, "both.txt"));
            },
            f =>
            {
                File.WriteAllText(Path.Combine(f, App), "one\nsecond\nthree\n");
                File.WriteAllBytes(Path.Combine(f, "data.bin"), [0, 2]);
                File.WriteAllText(Path.Combine(f, "both.txt"), "changed\n");
            });

        var merge = await t.Git.IntegrateAsync(t.Path, Run, snapshot, results);

        Assert.Equal(["both.txt", "data.bin", App], merge.Conflicts);
        Assert.Equal([App], await t.Git.UnresolvedAsync(t.Path, ["doc.md", "missing.txt", "../out.txt", .. merge.Conflicts]));
        Assert.Contains($">>>>>>> refs/kanbanshift/runs/{Run}/worker-2", t.Read(App));
        Assert.DoesNotContain("|||||||", t.Read(App));
        Assert.Equal([0, 1], File.ReadAllBytes(t.File("data.bin")));
        Assert.Equal("changed\n", t.Read("both.txt"));
        // Also far behind the first piece that is read.
        var marker = t.Read(App);
        t.Write(App, new string('x', 65_530) + "\n" + marker);
        Assert.Equal([App], await t.Git.UnresolvedAsync(t.Path, [App]));
        t.Write(App, "one\nboth\nthree\n");
        Assert.Empty(await t.Git.UnresolvedAsync(t.Path, merge.Conflicts));
    }

    [Fact]
    public async Task A_dependent_agent_starts_with_the_results_it_needs()
    {
        using var t = await Team.CreateAsync();
        var (snapshot, results) = await t.WorkAsync(
            f => File.WriteAllText(Path.Combine(f, "api.txt"), "api\n"),
            f => File.WriteAllText(Path.Combine(f, "ui.txt"), "ui\n"));

        var start = await t.Git.CombineAsync(t.Path, Run, 3, snapshot, results);
        Assert.Empty(start.Conflicts);
        Assert.False(File.Exists(t.File("api.txt")));
        var folder = await t.Git.CreateWorkerAsync(t.Path, Run, 3, start.Commit);
        Assert.Equal("api\n", File.ReadAllText(Path.Combine(folder, "api.txt")));
        File.WriteAllText(Path.Combine(folder, "api.txt"), "api\ntested\n");
        var third = await t.Git.CaptureAsync(folder, Run, 3, start.Commit);
        Assert.Equal(["api.txt"], third.Files);

        var merge = await t.Git.IntegrateAsync(t.Path, Run, snapshot, [.. results, third.Commit]);
        Assert.Empty(merge.Conflicts);
        Assert.Equal(["api.txt", "ui.txt"], merge.Files);
        Assert.Equal("api\ntested\n", t.Read("api.txt"));
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public async Task Line_endings_stay_as_they_are_and_cause_no_conflict(string autocrlf)
    {
        using var t = await Team.CreateAsync();
        await t.GitAsync("config", "core.autocrlf", autocrlf);
        t.Write("windows.txt", "one\r\ntwo\r\nthree\r\n");
        await t.GitAsync("add", "-A");
        await t.GitAsync("commit", "-q", "-m", "crlf");
        var (snapshot, results) = await t.WorkAsync(
            f => File.WriteAllText(Path.Combine(f, "windows.txt"), File.ReadAllText(Path.Combine(f, "windows.txt")).Replace("one", "ONE", StringComparison.Ordinal)),
            f => File.WriteAllText(Path.Combine(f, "windows.txt"), File.ReadAllText(Path.Combine(f, "windows.txt")).Replace("three", "THREE", StringComparison.Ordinal)));
        var merge = await t.Git.IntegrateAsync(t.Path, Run, snapshot, results);
        Assert.Empty(merge.Conflicts);
        Assert.Equal("ONE\r\ntwo\r\nTHREE\r\n", t.Read("windows.txt"));
    }

    [Fact]
    public async Task A_file_that_a_program_holds_changes_nothing_and_a_later_try_completes()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to replace an open file.");
        using var t = await Team.CreateAsync();
        var (snapshot, results) = await t.WorkAsync(f =>
        {
            File.WriteAllText(Path.Combine(f, "a.txt"), "new\n");
            File.WriteAllText(Path.Combine(f, App), "changed\n");
            File.Delete(Path.Combine(f, "README.md"));
        });
        var before = await t.FilesAsync();

        using (new FileStream(t.File(App), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failed = await Assert.ThrowsAsync<WorkspaceException>(() => t.Git.IntegrateAsync(t.Path, Run, snapshot, results));
            Assert.Equal("integrate_failed", failed.Code);
            Assert.Contains("app.txt", failed.Detail, StringComparison.Ordinal);
        }

        Assert.Equal(before, await t.FilesAsync());
        await t.Git.IntegrateAsync(t.Path, Run, snapshot, results);
        Assert.Equal("changed\n", t.Read(App));
        Assert.False(File.Exists(t.File("README.md")));
    }

    [Fact]
    public async Task Files_that_the_folder_cannot_hold_are_left_out_and_named()
    {
        using var t = await Team.CreateAsync();
        t.Write(".gitignore", "local.txt\nout/\nmoved.txt\n");
        t.Write("source.txt", string.Join('\n', Enumerable.Range(1, 30)));
        await t.GitAsync("add", "-A");
        await t.GitAsync("commit", "-q", "-m", "ignore");
        t.Write("local.txt", "secret of the user\n");
        t.Write("moved.txt", "of the user\n");
        t.Write("out/result.txt", "of the user\n");
        var ignoresCase = (await t.GitAsync("config", "--type=bool", "--default=false", "core.ignorecase")).Trim() == "true";
        var (snapshot, results) = await t.WorkAsync(
            f =>
            {
                File.WriteAllText(Path.Combine(f, "local.txt"), "agent\n");
                File.WriteAllText(Path.Combine(f, "out"), "a file\n");
                File.Move(Path.Combine(f, "source.txt"), Path.Combine(f, "moved.txt"));
                File.WriteAllText(Path.Combine(f, ".gitignore"), "");
                File.WriteAllText(Path.Combine(f, "Notes.txt"), "one\n");
            },
            f => File.WriteAllText(Path.Combine(f, "notes.txt"), "two\n"));

        var merge = await t.Git.IntegrateAsync(t.Path, Run, snapshot, results);

        string[] expected = ["local.txt", "moved.txt", .. ignoresCase ? new[] { "notes.txt" } : [], "out", "source.txt"];
        Assert.Equal(expected, merge.Conflicts);
        Assert.Equal("secret of the user\n", t.Read("local.txt"));
        Assert.Equal("of the user\n", t.Read("moved.txt"));
        Assert.Equal("of the user\n", t.Read("out/result.txt"));
        Assert.True(File.Exists(t.File("source.txt")));
        Assert.Equal("one\n", t.Read("Notes.txt"));
        Assert.Contains("Notes.txt", merge.Files);
        Assert.Equal("agent", await t.GitAsync("show", TeamGitNames.MergedRef(Run) + ":local.txt"));
    }

    [Fact]
    public async Task A_second_try_starts_clean_even_when_the_old_folder_is_in_use()
    {
        using var t = await Team.CreateAsync();
        var snapshot = (await t.Git.SnapshotAsync(t.Path, Run)).Commit;
        var first = await t.Git.CreateWorkerAsync(t.Path, Run, 1, snapshot);
        File.WriteAllText(Path.Combine(first, "rest.txt"), "rest\n");
        var second = await t.Git.CreateWorkerAsync(t.Path, Run, 1, snapshot);
        Assert.Equal(first, second);
        Assert.False(File.Exists(Path.Combine(second, "rest.txt")));

        if (OperatingSystem.IsWindows())
        {
            using (new FileStream(Path.Combine(second, "README.md"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var third = await t.Git.CreateWorkerAsync(t.Path, Run, 1, snapshot);
                Assert.Equal(second + "b", third);
                Assert.Empty((await t.Git.CaptureAsync(third, Run, 1, snapshot)).Files);
            }
        }

        await t.Git.RemoveAsync(t.Path, Run, keepResults: false);
        Assert.Empty(Directory.GetDirectories(t.Workers));
    }

    [Fact]
    public async Task Removing_a_worker_keeps_what_its_links_point_to()
    {
        using var t = await Team.CreateAsync();
        var outside = Directory.CreateDirectory(Path.Combine(t.Root, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
        t.Write(".gitignore", "node_modules\n");
        var folder = await t.Git.CreateWorkerAsync(t.Path, Run, 1, (await t.Git.SnapshotAsync(t.Path, Run)).Commit);
        TestOs.LinkFolder(Path.Combine(folder, "node_modules"), outside);
        File.SetAttributes(Path.Combine(folder, "README.md"), FileAttributes.ReadOnly);
        await t.Git.RemoveAsync(t.Path, Run, keepResults: false);
        Assert.Empty(Directory.GetDirectories(t.Workers));
        Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
    }

    [Fact]
    public async Task Clean_up_removes_what_a_crash_left_and_nothing_else()
    {
        using var t = await Team.CreateAsync();
        const string kept = "01JKEEP000000000000000CD34";
        var snapshot = (await t.Git.SnapshotAsync(t.Path, Run)).Commit;
        var lost = await t.Git.CreateWorkerAsync(t.Path, Run, 1, snapshot);
        var keptFolder = await t.Git.CreateWorkerAsync(t.Path, kept, 1, (await t.Git.SnapshotAsync(t.Path, kept)).Commit);
        var user = Path.Combine(t.Workers, "aaaaaa-w1");
        await t.GitAsync("worktree", "add", "-q", "--detach", "--lock", "--reason", "mine", user);
        // Half created: Git has no index for it yet.
        var gitDir = (await GitTestRepo.RunAsync(lost, "rev-parse", "--absolute-git-dir")).Trim();
        File.Delete(Path.Combine(gitDir, "index"));
        var incomplete = await Assert.ThrowsAsync<WorkspaceException>(() => t.Git.CaptureAsync(lost, Run, 1, snapshot));
        Assert.Equal("worker_incomplete", incomplete.Code);
        var removedHalf = Directory.CreateDirectory(Path.Combine(t.Workers, "abcdef-w2.ks-remove-12ab")).FullName;
        File.WriteAllText(Path.Combine(removedHalf, ".git"), "gitdir: " + Path.Combine(t.Path, ".git", "worktrees", "abcdef-w2"));
        var foreign = Directory.CreateDirectory(Path.Combine(t.Workers, "abcdef-w3.ks-remove-12ab")).FullName;
        File.WriteAllText(Path.Combine(foreign, ".git"), "gitdir: " + Path.Combine(t.Root, "other", ".git", "worktrees", "abcdef-w3"));

        // This instance made both runs, so it spares them. One that starts later does not know them.
        await t.Git.CleanUpAsync(t.Path, []);
        Assert.True(Directory.Exists(lost));
        using var later = Team.NewGit();
        await later.CleanUpAsync(t.Path, [kept]);

        Assert.False(Directory.Exists(lost) || Directory.Exists(removedHalf));
        Assert.True(Directory.Exists(keptFolder) && Directory.Exists(user) && Directory.Exists(foreign));
        Assert.DoesNotContain(Run, await t.RefsAsync());
        Assert.Contains(kept, await t.RefsAsync());
        await later.CleanUpAsync(Path.Combine(t.Root, "missing"), []);
    }

    [Fact]
    public async Task Results_that_cannot_be_used_are_refused()
    {
        using var t = await Team.CreateAsync();
        var snapshot = (await t.Git.SnapshotAsync(t.Path, Run)).Commit;
        var folder = await t.Git.CreateWorkerAsync(t.Path, Run, 1, snapshot);
        var nested = Directory.CreateDirectory(Path.Combine(folder, "nested")).FullName;
        await GitTestRepo.RunAsync(nested, "init", "-q");
        File.WriteAllText(Path.Combine(nested, "a.txt"), "a");
        Assert.Equal("nested_repository", (await Assert.ThrowsAsync<WorkspaceException>(() => t.Git.CaptureAsync(folder, Run, 1, snapshot))).Code);
        await GitTestRepo.ConfigureIdentityAsync(nested);
        await GitTestRepo.RunAsync(nested, "add", "-A");
        await GitTestRepo.RunAsync(nested, "commit", "-q", "-m", "a");
        Assert.Equal("nested_repository", (await Assert.ThrowsAsync<WorkspaceException>(() => t.Git.CaptureAsync(folder, Run, 1, snapshot))).Code);

        var before = await t.FilesAsync();
        foreach (var wrong in new[] { new string('a', 40), (await t.GitAsync("rev-parse", "HEAD")).Trim() })
        {
            Assert.Equal("stale_result", (await Assert.ThrowsAsync<WorkspaceException>(() => t.Git.IntegrateAsync(t.Path, Run, snapshot, [wrong]))).Code);
        }

        Assert.Equal("worktree_failed", (await Assert.ThrowsAsync<WorkspaceException>(() => t.Git.CreateWorkerAsync(t.Path, Run, 2, new string('a', 40)))).Code);
        Assert.Equal(before, await t.FilesAsync());
    }

    [Fact]
    public async Task Workers_and_their_refs_stay_out_of_sight()
    {
        using var t = await Team.CreateAsync();
        await t.GitAsync("switch", "-q", "--detach");
        t.Write("lost.txt", "lost\n");
        await t.GitAsync("add", "-A");
        await t.GitAsync("commit", "-q", "-m", "only here");
        var head = (await t.GitAsync("rev-parse", "HEAD")).Trim();
        var folder = await t.Git.CreateWorkerAsync(t.Path, Run, 1, (await t.Git.SnapshotAsync(t.Path, Run)).Commit);

        Assert.True(await GitService.HasUnreachableCommitsAsync(t.Path, head));
        await t.GitAsync("branch", "keeps", head);
        Assert.False(await GitService.HasUnreachableCommitsAsync(t.Path, head));
        var worktrees = new WorktreeService(new GitService(new SecretRedactor()));
        var error = await Assert.ThrowsAsync<GitOperationException>(() => worktrees.RemoveAsync(t.Path, folder));
        Assert.Equal("unknown_worktree", error.Code);
        Assert.Contains(await worktrees.ListAsync(t.Path), TeamGitNames.IsWorker);
    }

    [Fact]
    public async Task Workers_of_a_ticket_worktree_are_next_to_it()
    {
        using var t = await Team.CreateAsync();
        var ticket = Path.Combine(t.Root, "wt", "PROJ-7");
        await t.GitAsync("worktree", "add", "-q", "-b", "proj-7", ticket);
        var snapshot = await t.Git.SnapshotAsync(ticket, Run);
        var folder = await t.Git.CreateWorkerAsync(ticket, Run, 1, snapshot.Commit);
        Assert.Equal(Path.Combine(t.Root, "wt", TeamGitNames.WorkerFolder(Run, 1)), folder);
        File.WriteAllText(Path.Combine(folder, "new.txt"), "new\n");
        var result = await t.Git.CaptureAsync(folder, Run, 1, snapshot.Commit);
        await t.Git.IntegrateAsync(ticket, Run, snapshot.Commit, [result.Commit]);
        Assert.Equal("new\n", File.ReadAllText(Path.Combine(ticket, "new.txt")));
        Assert.Equal("?? new.txt", (await GitTestRepo.RunAsync(ticket, "status", "--porcelain")).Trim());
        Assert.False(File.Exists(t.File("new.txt")));
    }

    private static void Clear(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
    }

    private sealed class Team : IDisposable
    {
        private readonly GitTestRepo _repo;

        private Team(GitTestRepo repo)
        {
            _repo = repo;
        }

        public TeamWorkspaces Git { get; } = NewGit();

        public string Path => _repo.Path;

        public string Root => _repo.Root;

        public string Workers => _repo.Path + ".worktrees";

        public static async Task<Team> CreateAsync() => new(await GitTestRepo.CreateAsync(withRemote: false));

        public static TeamWorkspaces NewGit() => new(new FingerprintService(TimeProvider.System), new WorktreeService(new GitService(new SecretRedactor())),
            new WorkspaceGitCache(), NullLogger<TeamWorkspaces>.Instance);

        public string File(string relative) => System.IO.Path.Combine(Path, relative);

        public string Read(string relative) => System.IO.File.ReadAllText(File(relative));

        public void Write(string relative, string content) => _repo.Write(relative, content);

        public Task<string> GitAsync(params string[] args) => _repo.GitAsync(args);

        public Task<string> RefsAsync() => GitAsync("for-each-ref", "--format=%(refname)", "refs/kanbanshift");

        public async Task<(string Index, string Head, string Status)> StateAsync() =>
            (Convert.ToBase64String(await System.IO.File.ReadAllBytesAsync(File(".git/index"))), await GitAsync("rev-parse", "HEAD"),
                await GitAsync("--no-optional-locks", "status", "--porcelain"));

        public async Task<string> FilesAsync() => (await new FingerprintService(TimeProvider.System).ComputeAsync(Path)).Tree;

        /// <summary>One worker for each piece of work, from snapshot to stored results.</summary>
        public async Task<(string Snapshot, IReadOnlyList<string> Results)> WorkAsync(params Action<string>[] work)
        {
            var snapshot = (await Git.SnapshotAsync(Path, Run)).Commit;
            var results = await Task.WhenAll(work.Select(async (action, i) =>
            {
                var folder = await Git.CreateWorkerAsync(Path, Run, i + 1, snapshot);
                action(folder);
                return (await Git.CaptureAsync(folder, Run, i + 1, snapshot)).Commit;
            }));
            return (snapshot, results);
        }

        public void Dispose()
        {
            Git.Dispose();
            _repo.Dispose();
        }
    }
}
