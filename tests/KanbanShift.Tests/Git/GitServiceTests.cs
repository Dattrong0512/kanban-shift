using System.Text;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Git;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Tests;

public class GitStatusParserTests
{
    [Fact]
    public void Parses_branch_headers_and_every_entry_kind()
    {
        var output = string.Join('\0',
            "# branch.oid 1111111111111111111111111111111111111111",
            "# branch.head feature/x",
            "# branch.upstream origin/feature/x",
            "# branch.ab +2 -1",
            "1 M. N... 100644 100644 100644 aaa bbb staged only.txt",
            "1 MM N... 100644 100644 100644 aaa bbb both.txt",
            "2 R. N... 100644 100644 100644 aaa bbb R100 new name.txt",
            "old name.txt",
            "u UU N... 100644 100644 100644 100644 aaa bbb ccc conflict.txt",
            "? untracked file.txt",
            "");

        var s = GitStatusParser.Parse(output, null);

        Assert.Equal("feature/x", s.Branch);
        Assert.Equal("origin/feature/x", s.Upstream);
        Assert.Equal((2, 1), (s.Ahead, s.Behind));
        Assert.Contains(s.Files, f => f.Path == "staged only.txt" && f.Kind == FileChangeKind.Staged);
        Assert.Equal(2, s.Files.Count(f => f.Path == "both.txt"));
        Assert.Contains(s.Files, f => f.Path == "new name.txt" && f.OriginalPath == "old name.txt" && f.IndexStatus == 'R');
        Assert.Contains(s.Files, f => f.Path == "conflict.txt" && f.Kind == FileChangeKind.Conflicted);
        Assert.Contains(s.Files, f => f.Path == "untracked file.txt" && f.Kind == FileChangeKind.Untracked);
    }

    [Fact]
    public void Repository_without_commits_has_no_head()
    {
        var s = GitStatusParser.Parse("# branch.oid (initial)\0# branch.head main\0", null);

        Assert.False(s.HasCommits);
        Assert.Null(s.HeadSha);
        Assert.Equal("main", s.Branch);
    }
}

public class GitServiceTests
{
    private static GitService Service() => new(new SecretRedactor());

    [Fact]
    public async Task Status_reports_staged_unstaged_untracked_and_ahead_count()
    {
        using var repo = await GitTestRepo.CreateAsync();
        repo.Write("src/app.txt", "one\nTWO\nthree\n");
        repo.Write("new.txt", "hello");
        repo.Write("README.md", "# changed\n");
        await repo.GitAsync("add", "README.md");

        var s = await Service().GetStatusAsync(repo.Path);

        Assert.Equal("main", s.Branch);
        Assert.Equal("origin/main", s.Upstream);
        Assert.Contains(s.Files, f => f.Path == "README.md" && f.Kind == FileChangeKind.Staged);
        Assert.Contains(s.Files, f => f.Path == "src/app.txt" && f.Kind == FileChangeKind.Unstaged);
        Assert.Contains(s.Files, f => f.Path == "new.txt" && f.Kind == FileChangeKind.Untracked);

        await repo.GitAsync("commit", "-q", "-m", "local");
        var after = await Service().GetStatusAsync(repo.Path);
        Assert.Equal(1, after.Ahead);
    }

    [Fact]
    public async Task Fetch_updates_behind_count_and_branch_list_shows_remote_branches()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.PushFromOtherCloneAsync("other.txt", "x");
        var git = Service();

        Assert.Equal(0, (await git.GetStatusAsync(repo.Path)).Behind);

        await git.FetchAsync(repo.Path);
        var status = await git.GetStatusAsync(repo.Path);
        Assert.Equal(1, status.Behind);
        Assert.NotNull(status.LastFetchedAt);

        var branches = await git.GetBranchesAsync(repo.Path);
        Assert.Equal("main", branches.Current);
        Assert.Contains(branches.Remote, r => r.Name == "origin/main" && r.HasLocal);
        Assert.DoesNotContain(branches.Remote, r => r.Name.EndsWith("/HEAD", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Switch_refuses_a_dirty_tree_and_never_stashes()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("branch", "feature");
        repo.Write("src/app.txt", "dirty\n");

        var ex = await Assert.ThrowsAsync<GitOperationException>(() => Service().SwitchAsync(repo.Path, "feature", null));

        Assert.Equal("dirty", ex.Code);
        Assert.Equal("dirty\n", File.ReadAllText(Path.Combine(repo.Path, "src/app.txt")));
        Assert.Equal("main", (await Service().GetStatusAsync(repo.Path)).Branch);
    }

    [Fact]
    public async Task Switch_to_local_and_to_remote_tracking_branch()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("branch", "feature");
        var git = Service();

        Assert.Equal("feature", (await git.SwitchAsync(repo.Path, "feature", null)).Branch);

        await repo.GitAsync("push", "-q", "origin", "feature:refs/heads/remote-only");
        await git.FetchAsync(repo.Path);
        var status = await git.SwitchAsync(repo.Path, "remote-only", "origin/remote-only");
        Assert.Equal("remote-only", status.Branch);
        Assert.Equal("origin/remote-only", status.Upstream);
    }

    [Fact]
    public async Task Switch_rejects_option_like_branch_names()
    {
        using var repo = await GitTestRepo.CreateAsync();

        var ex = await Assert.ThrowsAsync<GitOperationException>(() => Service().SwitchAsync(repo.Path, "--orphan", null));

        Assert.Equal("invalid_branch", ex.Code);
    }

    [Fact]
    public async Task Publish_sets_upstream_then_pushes_plainly()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("switch", "-q", "-c", "feature/login");
        repo.Write("login.txt", "a");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "login");
        var git = Service();

        var preview = await git.PreviewPublishAsync(repo.Path, null);
        Assert.False(preview.HasUpstream);
        Assert.Equal("git push -u origin feature/login", preview.Command);
        Assert.Equal(1, preview.CommitsToPush);
        Assert.Empty(preview.SecretWarnings);

        await git.PushAsync(repo.Path, null, acknowledgeSecrets: false);
        Assert.Equal("origin/feature/login", (await git.GetStatusAsync(repo.Path)).Upstream);

        repo.Write("login.txt", "b");
        await repo.GitAsync("commit", "-q", "-am", "more");
        Assert.Equal("git push", (await git.PreviewPublishAsync(repo.Path, null)).Command);

        await git.PushAsync(repo.Path, null, false);
        Assert.Equal(0, (await git.GetStatusAsync(repo.Path)).Ahead);
    }

    [Fact]
    public async Task Diverged_push_is_rejected_not_forced()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.PushFromOtherCloneAsync("other.txt", "x");
        repo.Write("mine.txt", "y");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "mine");

        var ex = await Assert.ThrowsAsync<GitOperationException>(() => Service().PushAsync(repo.Path, null, false));

        Assert.Equal("push_rejected", ex.Code);
        var remoteLog = await GitTestRepo.RunAsync(repo.RemotePath, "log", "--format=%s", "main");
        Assert.Contains("from other clone", remoteLog, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Secrets_in_outgoing_commits_need_acknowledgement_and_are_masked()
    {
        using var repo = await GitTestRepo.CreateAsync();
        const string token = "ghp_abcdefghijklmnopqrstuvwxyz0123456789";
        repo.Write("config.txt", $"token = {token}\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "oops");
        var git = Service();

        var preview = await git.PreviewPublishAsync(repo.Path, null);

        var warning = Assert.Single(preview.SecretWarnings);
        Assert.StartsWith("config.txt:", warning, StringComparison.Ordinal);
        Assert.DoesNotContain(token, warning, StringComparison.Ordinal);

        var ex = await Assert.ThrowsAsync<GitOperationException>(() => git.PushAsync(repo.Path, null, acknowledgeSecrets: false));
        Assert.Equal("secrets_detected", ex.Code);
    }

    [Fact]
    public async Task Commit_includes_only_selected_paths_including_new_and_deleted_files()
    {
        using var repo = await GitTestRepo.CreateAsync();
        repo.Write("README.md", "# not selected\n");
        repo.Write("added.txt", "new");
        File.Delete(Path.Combine(repo.Path, "src", "app.txt"));
        repo.Write("src/other.txt", "x");
        var git = Service();

        var result = await git.CommitAsync(repo.Path, "PROJ-1: test commit\n\nbody", ["added.txt", "src/app.txt", "src/other.txt"]);

        Assert.Equal("PROJ-1: test commit", result.Summary);
        var files = await repo.GitAsync("show", "--name-status", "--format=", "HEAD");
        Assert.Contains("A\tadded.txt", files, StringComparison.Ordinal);
        Assert.Contains("D\tsrc/app.txt", files, StringComparison.Ordinal);
        Assert.Contains("A\tsrc/other.txt", files, StringComparison.Ordinal);
        Assert.DoesNotContain("README.md", files, StringComparison.Ordinal);

        var status = await git.GetStatusAsync(repo.Path);
        Assert.Contains(status.Files, f => f.Path == "README.md" && f.Kind == FileChangeKind.Unstaged);
    }

    [Fact]
    public async Task Failing_pre_commit_hook_blocks_the_commit_and_reports_its_output()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var hook = Path.Combine(repo.Path, ".git", "hooks", "pre-commit");
        await File.WriteAllTextAsync(hook, "#!/bin/sh\necho 'lint failed: fix me' >&2\nexit 1\n", new UTF8Encoding(false));
        TestOs.MakeExecutable(hook);
        repo.Write("a.txt", "a");

        var ex = await Assert.ThrowsAsync<GitOperationException>(() => Service().CommitAsync(repo.Path, "msg", ["a.txt"]));

        Assert.Equal("commit_failed", ex.Code);
        Assert.Contains("lint failed: fix me", ex.Detail, StringComparison.Ordinal);
        Assert.Equal("initial", (await repo.GitAsync("log", "-1", "--format=%s")).Trim());
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("--all")]
    public async Task Commit_rejects_paths_outside_the_repository(string path)
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);

        var ex = await Assert.ThrowsAsync<GitOperationException>(() => Service().CommitAsync(repo.Path, "msg", [path]));

        Assert.Equal("invalid_path", ex.Code);
    }

    [Fact]
    public async Task Status_reports_whether_repository_has_a_remote()
    {
        using var localOnly = await GitTestRepo.CreateAsync(withRemote: false);
        var git = Service();

        var withoutRemote = await git.GetStatusAsync(localOnly.Path);
        Assert.False(withoutRemote.HasRemote);

        using var withRemoteRepo = await GitTestRepo.CreateAsync(withRemote: true);
        var withRemote = await git.GetStatusAsync(withRemoteRepo.Path);
        Assert.True(withRemote.HasRemote);

        await localOnly.GitAsync("remote", "add", "origin", withRemoteRepo.RemotePath);
        var afterAddingRemote = await git.GetStatusAsync(localOnly.Path);
        Assert.True(afterAddingRemote.HasRemote);
    }

    [Fact]
    public async Task Stage_rejects_nested_git_repository_with_nested_repository_code()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var nested = Path.Combine(repo.Path, "extras");
        Directory.CreateDirectory(nested);
        await GitTestRepo.RunAsync(nested, "init", "-q", "-b", "main");
        await GitTestRepo.ConfigureIdentityAsync(nested);
        File.WriteAllText(Path.Combine(nested, "README.md"), "nested\n");
        await GitTestRepo.RunAsync(nested, "add", "README.md");
        await GitTestRepo.RunAsync(nested, "commit", "-q", "-m", "nested init");

        var git = Service();
        var status = await git.GetStatusAsync(repo.Path);
        var nestedEntry = Assert.Single(status.Files, f => f.Path.TrimEnd('/') == "extras");
        Assert.True(nestedEntry.IsNestedRepository);

        var withSlashEx = await Assert.ThrowsAsync<GitOperationException>(() => git.StageAsync(repo.Path, ["extras/"]));
        Assert.Equal("nested_repository", withSlashEx.Code);

        var withoutSlashEx = await Assert.ThrowsAsync<GitOperationException>(() => git.StageAsync(repo.Path, ["extras"]));
        Assert.Equal("nested_repository", withoutSlashEx.Code);

        var staged = await repo.GitAsync("ls-files", "--stage");
        Assert.DoesNotContain("160000", staged, StringComparison.Ordinal);
        Assert.DoesNotContain("extras", staged, StringComparison.Ordinal);
    }
}
