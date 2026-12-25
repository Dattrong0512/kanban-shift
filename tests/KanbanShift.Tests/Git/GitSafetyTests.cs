using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Infrastructure.Windows;
using KanbanShift.Modules.Git;
using KanbanShift.Modules.Git.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

/// <summary>Files without a content change, stale locks, commands that must finish, and discarding edits (D26).</summary>
public class GitSafetyTests
{
    private const string AppFile = "src/app.txt";

    private static GitService Service() => new(new SecretRedactor());

    /// <summary>Checked out with CRLF, then rewritten with LF: Git status says modified, Git diff finds nothing.</summary>
    private static async Task RewriteLineEndingsAsync(GitTestRepo repo, string file = AppFile)
    {
        var full = Path.Combine(repo.Path, file);
        await repo.GitAsync("config", "core.autocrlf", "true");
        File.Delete(full);
        await repo.GitAsync("checkout", "--", file);
        var text = File.ReadAllText(full);
        Assert.Contains("\r\n", text);
        await repo.GitAsync("config", "core.autocrlf", "input");
        File.WriteAllText(full, text.Replace("\r\n", "\n"));
        Assert.Contains(file, await repo.GitAsync("status", "--porcelain"));
        Assert.DoesNotContain(file, await repo.GitAsync("diff", "--name-only"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Commits_reject_new_markers_in_index(bool all)
    {
        using var repo = await GitTestRepo.CreateAsync();
        var head = await repo.GitAsync("rev-parse", "HEAD");
        repo.Write("unresolved.txt", "<<<<<<< ours\nleft\n=======\nright\n>>>>>>> theirs\n");
        await repo.GitAsync("add", "unresolved.txt");
        if (!all)
        {
            repo.Write("unresolved.txt", "only the worktree is clean\n");
        }

        var git = Service();
        var ex = await Assert.ThrowsAsync<GitOperationException>(() => all
            ? git.CommitAllAsync(repo.Path, "blocked")
            : git.CommitStagedAsync(repo.Path, "blocked"));
        Assert.Equal("conflict_markers", ex.Code);
        Assert.Contains("unresolved.txt", ex.Detail, StringComparison.Ordinal);
        Assert.Equal(head, await repo.GitAsync("rev-parse", "HEAD"));
    }

    [Fact]
    public async Task Resolution_survives_new_service_and_requires_staged_clean_files_to_continue()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("switch", "-c", "other");
        repo.Write("README.md", "other\n");
        await repo.GitAsync("commit", "-am", "other");
        await repo.GitAsync("switch", "main");
        repo.Write("README.md", "main\n");
        await repo.GitAsync("commit", "-am", "main");

        var preview = await Service().PreviewMergeAsync(repo.Path, "other");
        await Service().StartResolutionAsync(repo.Path, "other", preview.PreviewToken, default);
        var pending = GitService.PendingMergeHead(repo.Path);
        Assert.Equal(preview.SourceSha, pending);
        var unmerged = await Assert.ThrowsAsync<GitOperationException>(() => Service().CommitAllAsync(repo.Path, "blocked"));
        Assert.Equal("unresolved_conflicts", unmerged.Code);
        Assert.Contains("README.md", unmerged.Detail, StringComparison.Ordinal);
        repo.Write("README.md", "resolved\n");
        await Service().StageAsync(repo.Path, ["README.md"]);
        await Service().FinishResolutionAsync(repo.Path, pending, false, default);
        Assert.Null(GitService.PendingMergeHead(repo.Path));
        Assert.Equal(preview.SourceSha, (await repo.GitAsync("rev-parse", "HEAD^2")).Trim());
    }

    [Fact]
    public async Task A_markdown_heading_underlined_with_equals_signs_is_not_a_conflict_marker()
    {
        using var repo = await GitTestRepo.CreateAsync();
        repo.Write("guide.md", "License\n=======\n\nText\n");
        await Service().CommitAllAsync(repo.Path, "Add a guide");
        Assert.Equal("Add a guide", (await repo.GitAsync("log", "-1", "--format=%s")).Trim());
    }

    [Fact]
    public async Task Amend_rejects_conflict_markers_without_rewriting_head()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var head = (await repo.GitAsync("rev-parse", "HEAD")).Trim();
        repo.Write(AppFile, "<<<<<<< ours\nleft\n=======\nright\n>>>>>>> theirs\n");
        await repo.GitAsync("add", AppFile);
        var ex = await Assert.ThrowsAsync<GitOperationException>(() => Service().CommitStagedAsync(repo.Path, "blocked", head, default));
        Assert.Equal("conflict_markers", ex.Code);
        Assert.Contains(AppFile, ex.Detail, StringComparison.Ordinal);
        Assert.Equal(head, (await repo.GitAsync("rev-parse", "HEAD")).Trim());
    }

    [Fact]
    public async Task Reviewed_merge_rejects_a_changed_source_tip()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("switch", "-c", "other");
        await repo.GitAsync("commit", "--allow-empty", "-m", "first");
        await repo.GitAsync("switch", "main");
        var git = Service();
        var preview = await git.PreviewMergeAsync(repo.Path, "other");
        await repo.GitAsync("switch", "other");
        await repo.GitAsync("commit", "--allow-empty", "-m", "second");
        await repo.GitAsync("switch", "main");

        var ex = await Assert.ThrowsAsync<GitOperationException>(() => git.MergeReviewedAsync(repo.Path, "other", preview.PreviewToken, default));
        Assert.Equal("preview_stale", ex.Code);
        Assert.Equal(preview.TargetSha, (await repo.GitAsync("rev-parse", "HEAD")).Trim());
    }

    [Fact]
    public async Task A_file_with_only_other_line_endings_is_not_a_change()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await RewriteLineEndingsAsync(repo);
        var git = Service();

        var clean = await git.GetStatusAsync(repo.Path);
        Assert.Empty(clean.Files);
        Assert.True(clean.IsClean);
        Assert.Empty((await new GitDiffService().GetChangesAsync(repo.Path, DiffMode.Current, null)).Files);

        repo.Write("README.md", "# edited\n");
        Assert.Equal("README.md", Assert.Single((await git.GetStatusAsync(repo.Path)).Files).Path);

        File.AppendAllText(Path.Combine(repo.Path, AppFile), "four\n");
        Assert.Contains((await git.GetStatusAsync(repo.Path)).Files, f => f.Path == AppFile && f.Kind == FileChangeKind.Unstaged);
    }

    [Fact]
    public async Task A_staged_file_with_only_other_line_endings_on_disk_is_only_staged()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("config", "core.autocrlf", "input");
        repo.Write(AppFile, "one\r\nTWO\r\nthree\r\n");
        await repo.GitAsync("add", AppFile);
        repo.Write(AppFile, "one\nTWO\nthree\n");
        Assert.StartsWith("MM", await repo.GitAsync("status", "--porcelain"));

        var file = Assert.Single((await Service().GetStatusAsync(repo.Path)).Files);
        Assert.Equal((FileChangeKind.Staged, 'M', '.'), (file.Kind, file.IndexStatus, file.WorktreeStatus));

        var change = Assert.Single((await new GitDiffService().GetChangesAsync(repo.Path, DiffMode.Current, null)).Files);
        Assert.True(change.Staged);
        Assert.False(change.Unstaged);
    }

    [Fact]
    public async Task Other_kinds_of_changes_stay_listed_next_to_a_file_without_a_content_change()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var library = Path.Combine(repo.Root, "library");
        Directory.CreateDirectory(library);
        await GitTestRepo.RunAsync(library, "init", "-q", "-b", "main");
        await GitTestRepo.ConfigureIdentityAsync(library);
        await GitTestRepo.RunAsync(library, "commit", "-q", "--allow-empty", "-m", "library");
        await repo.GitAsync("-c", "protocol.file.allow=always", "submodule", "add", "-q", library, "library");
        repo.Write("gone.txt", "gone\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "more files");

        await RewriteLineEndingsAsync(repo);
        File.Delete(Path.Combine(repo.Path, "gone.txt"));
        File.WriteAllText(Path.Combine(repo.Path, "library", "new.txt"), "new");
        repo.Write("new.txt", "new");
        repo.Write("README.md", "# staged\n");
        await repo.GitAsync("add", "README.md");

        var status = await Service().GetStatusAsync(repo.Path);

        Assert.Equal(["README.md", "gone.txt", "library", "new.txt"], status.Files.Select(f => f.Path).Order(StringComparer.Ordinal));
        Assert.True(status.Files.Single(f => f.Path == "library").Submodule);
    }

    [Fact]
    public async Task Switching_works_when_only_line_endings_differ_on_disk()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("switch", "-q", "-c", "other");
        repo.Write(AppFile, "other\n");
        await repo.GitAsync("commit", "-q", "-am", "other");
        await repo.GitAsync("switch", "-q", "main");
        await RewriteLineEndingsAsync(repo);

        var after = await Service().SwitchAsync(repo.Path, "other", null);

        Assert.Equal("other", after.Branch);
        Assert.True(after.IsClean);
    }

    [Fact]
    public async Task Merging_works_when_only_line_endings_differ_on_disk()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("switch", "-q", "-c", "other");
        repo.Write(AppFile, "other\n");
        await repo.GitAsync("commit", "-q", "-am", "other");
        await repo.GitAsync("switch", "-q", "main");
        await RewriteLineEndingsAsync(repo);

        await Service().MergeAsync(repo.Path, "other");

        Assert.Equal(await repo.GitAsync("rev-parse", "other"), await repo.GitAsync("rev-parse", "HEAD"));
    }

    [Theory]
    [InlineData("stash", "push")]
    [InlineData("add", ".")]
    [InlineData("commit", "-qam", "edit")]
    [InlineData("switch", "other")]
    public async Task Commands_that_cannot_take_the_lock_report_index_locked(params string[] args)
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("branch", "other");
        var worktree = Path.Combine(repo.Root, "linked");
        await repo.GitAsync("worktree", "add", "-q", "-b", "linked", worktree);

        foreach (var (folder, gitDir) in new[] { (repo.Path, Path.Combine(repo.Path, ".git")), (worktree, Path.Combine(repo.Path, ".git", "worktrees", "linked")) })
        {
            File.WriteAllText(Path.Combine(folder, AppFile), "edited\n");
            var lockFile = Path.Combine(gitDir, "index.lock");
            File.WriteAllText(lockFile, "");

            var error = await Assert.ThrowsAsync<GitOperationException>(() => GitRunner.RunCheckedAsync(folder, args, "failed"));

            Assert.Equal("index_locked", error.Code);
            Assert.Contains(Path.GetFileName(folder), error.Message);
            Assert.True(File.Exists(lockFile));
        }
    }

    [Fact]
    public async Task The_lock_is_only_removed_when_it_is_old_and_unused_and_belongs_to_the_checkout()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var worktree = Path.Combine(repo.Root, "linked");
        await repo.GitAsync("worktree", "add", "-q", "-b", "linked", worktree);
        var mainLock = Path.Combine(repo.Path, ".git", "index.lock");
        var linkedLock = Path.Combine(repo.Path, ".git", "worktrees", "linked", "index.lock");
        var now = DateTime.UtcNow;
        File.WriteAllText(mainLock, "");
        File.WriteAllText(linkedLock, "");

        Assert.Equal("lock_in_use", Assert.Throws<GitOperationException>(() => IndexLock.Remove(worktree, now)).Code);

        File.SetLastWriteTimeUtc(mainLock, now.AddHours(-3));
        File.SetLastWriteTimeUtc(linkedLock, now.AddHours(-3));

        using (File.Open(linkedLock, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            Assert.NotNull(IndexLock.Read(worktree, now).Reason);
            Assert.Equal("lock_in_use", Assert.Throws<GitOperationException>(() => IndexLock.Remove(worktree, now)).Code);
            Assert.True(File.Exists(linkedLock));
        }

        var state = IndexLock.Read(worktree, now);
        Assert.True(state.Exists);
        Assert.Null(state.Reason);
        Assert.Equal(3 * 60 * 60, state.AgeSeconds);

        IndexLock.Remove(worktree, now);

        Assert.False(File.Exists(linkedLock));
        Assert.True(File.Exists(mainLock));
        Assert.False(IndexLock.Read(worktree, now).Exists);
    }

    /// <summary>A hook that says when it runs and waits until the test lets it go on.</summary>
    private static (string Started, string Go) WriteWaitingHook(GitTestRepo repo)
    {
        var started = Path.Combine(repo.Root, "started");
        var go = Path.Combine(repo.Root, "go");
        static string Shell(string path) => path.Replace('\\', '/');
        var hook = Path.Combine(repo.Path, ".git", "hooks", "pre-commit");
        File.WriteAllText(hook,
            $"#!/bin/sh\ntouch '{Shell(started)}'\nwhile [ ! -e '{Shell(go)}' ]; do sleep 0.05; done\n");
        TestOs.MakeExecutable(hook);
        return (started, go);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);

        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not met in time.");
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task A_cancelled_request_does_not_stop_a_command_that_writes()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var (started, go) = WriteWaitingHook(repo);
        repo.Write(AppFile, "edited\n");
        using var request = new CancellationTokenSource();

        var commit = GitRunner.RunAsync(repo.Path, ["commit", "-qam", "finished"], ct: request.Token);
        await WaitForAsync(() => File.Exists(started));
        await request.CancelAsync();
        var drained = GitRunner.WritesFinishedAsync(CancellationToken.None);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.False(commit.IsCompleted);
        Assert.False(drained.IsCompleted);

        File.WriteAllText(go, "");
        Assert.True((await commit).Ok);
        await drained.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Equal("finished", (await repo.GitAsync("log", "-1", "--format=%s")).Trim());
        Assert.False(File.Exists(Path.Combine(repo.Path, ".git", "index.lock")));
    }

    [Fact]
    public async Task A_cancelled_request_still_stops_a_command_that_only_reads()
    {
        using var repo = await GitTestRepo.CreateAsync();
        using var request = new CancellationTokenSource();
        await repo.GitAsync("config", "alias.wait", "!sleep 20");

        var read = GitRunner.RunAsync(repo.Path, ["wait"], readOnly: true, ct: request.Token);
        await request.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task A_command_that_writes_still_has_a_timeout()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("config", "alias.wait", "!sleep 20");

        var error = await Assert.ThrowsAsync<GitOperationException>(() =>
            GitRunner.RunAsync(repo.Path, ["wait"], TimeSpan.FromMilliseconds(300)));

        Assert.Equal("git_timeout", error.Code);
    }

    /// <summary>The API of the project folder's checkout, with a recycle bin that is a plain folder.</summary>
    private sealed class Api : IAsyncDisposable
    {
        private string _cookie = "";
        private string _csrf = "";
        private string _url = "";

        public HostFixture Host { get; private set; } = null!;

        public string Bin { get; private set; } = "";

        public static async Task<Api> StartAsync(GitTestRepo repo)
        {
            var api = new Api { Host = await HostFixture.StartAsync(), Bin = Path.Combine(repo.Root, "bin") };
            (api._cookie, api._csrf) = await api.Host.LoginAsync();
            Directory.CreateDirectory(api.Bin);
            api.Host.App.Services.GetRequiredService<GitService>().Recycle = files =>
            {
                foreach (var file in files)
                {
                    File.Move(file, Path.Combine(api.Bin, Path.GetFileName(file)));
                }

                return Task.FromResult<IReadOnlyList<string>>([]);
            };

            using var created = await api.SendAsync(HttpMethod.Post, "/api/projects", new { path = repo.Path });
            created.EnsureSuccessStatusCode();
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
            var list = $"/api/projects/{id}/git/checkouts";
            using var checkouts = await api.SendAsync(HttpMethod.Get, list);
            var primary = (await checkouts.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Single(c => c.GetProperty("primary").GetBoolean());
            api._url = $"{list}/{primary.GetProperty("id").GetString()}/";
            return api;
        }

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, CancellationToken ct = default)
        {
            using var client = Host.Client();
            var request = new HttpRequestMessage(method, path.StartsWith('/') ? path : _url + path);

            if (method == HttpMethod.Post)
            {
                request.Content = JsonContent.Create(body ?? new { });
            }

            request.Headers.Add("Cookie", _cookie);
            request.Headers.Add("Origin", Host.Origin);
            request.Headers.Add(LocalSecurityMiddleware.CsrfHeader, _csrf);
            return await client.SendAsync(request, ct);
        }

        public async Task<(HttpStatusCode Status, JsonElement Body)> DiscardAsync(params string[] paths)
        {
            using var response = await SendAsync(HttpMethod.Post, "discard", new { paths });
            return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
        }

        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    [Fact]
    public async Task A_closed_tab_and_a_host_that_stops_do_not_break_a_running_commit()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var (started, go) = WriteWaitingHook(repo);
        await using var api = await Api.StartAsync(repo);
        repo.Write(AppFile, "edited\n");
        using var tab = new CancellationTokenSource();

        var commit = api.SendAsync(HttpMethod.Post, "commit", new { scope = "all", message = "finished" }, tab.Token);
        await WaitForAsync(() => File.Exists(started));
        await tab.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => commit);
        var stop = api.Host.App.StopAsync(TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(stop.IsCompleted);
        File.WriteAllText(go, "");
        await stop;

        Assert.Equal("finished", (await repo.GitAsync("log", "-1", "--format=%s")).Trim());
        Assert.False(File.Exists(Path.Combine(repo.Path, ".git", "index.lock")));
    }

    [Fact]
    public async Task A_stale_lock_is_reported_and_removed_only_on_request()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await using var api = await Api.StartAsync(repo);
        var lockFile = Path.Combine(repo.Path, ".git", "index.lock");
        repo.Write(AppFile, "edited\n");
        File.WriteAllText(lockFile, "");

        using var young = await api.SendAsync(HttpMethod.Post, "remove-lock");
        Assert.Equal(HttpStatusCode.Conflict, young.StatusCode);
        File.SetLastWriteTimeUtc(lockFile, DateTime.UtcNow.AddHours(-3));

        using var stash = await api.SendAsync(HttpMethod.Post, "stash");
        Assert.Equal("index_locked", (await stash.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.True(File.Exists(lockFile));

        using var read = await api.SendAsync(HttpMethod.Get, "lock");
        var state = await read.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(state.GetProperty("exists").GetBoolean());
        Assert.InRange(state.GetProperty("ageSeconds").GetInt64(), 10_790, 10_900);
        Assert.Equal(JsonValueKind.Null, state.GetProperty("reason").ValueKind);

        using var removed = await api.SendAsync(HttpMethod.Post, "remove-lock");
        removed.EnsureSuccessStatusCode();
        Assert.False(File.Exists(lockFile));
        using var again = await api.SendAsync(HttpMethod.Post, "stash");
        again.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Discard_restores_tracked_files_from_the_index_and_recycles_new_ones()
    {
        using var repo = await GitTestRepo.CreateAsync();
        repo.Write("page[1].txt", "page\n");
        repo.Write("page1.txt", "other page\n");
        repo.Write("deleted.txt", "back\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "files");
        await using var api = await Api.StartAsync(repo);
        repo.Write(AppFile, "staged\n");
        await repo.GitAsync("add", AppFile);
        repo.Write(AppFile, "staged and edited\n");
        repo.Write("page[1].txt", "edited\n");
        repo.Write("page1.txt", "keep this edit\n");
        File.Delete(Path.Combine(repo.Path, "deleted.txt"));
        repo.Write("folder/deep/new.txt", "new\n");
        repo.Write("stays.txt", "untouched\n");

        var (status, body) = await api.DiscardAsync(AppFile, "page[1].txt", "deleted.txt", "folder/deep/new.txt");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("staged\n", File.ReadAllText(Path.Combine(repo.Path, AppFile)));
        Assert.Equal("page\n", File.ReadAllText(Path.Combine(repo.Path, "page[1].txt")));
        Assert.Equal("keep this edit\n", File.ReadAllText(Path.Combine(repo.Path, "page1.txt")));
        Assert.Equal("back\n", File.ReadAllText(Path.Combine(repo.Path, "deleted.txt")));
        Assert.False(Directory.Exists(Path.Combine(repo.Path, "folder")));
        Assert.Equal("new\n", File.ReadAllText(Path.Combine(api.Bin, "new.txt")));
        Assert.Equal(
            ["page1.txt unstaged", AppFile + " staged", "stays.txt untracked"],
            body.GetProperty("status").GetProperty("files").EnumerateArray()
                .Select(f => $"{f.GetProperty("path").GetString()} {f.GetProperty("kind").GetString()}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Discard_refuses_everything_that_is_not_an_unstaged_or_new_file_and_then_changes_nothing()
    {
        using var repo = await GitTestRepo.CreateAsync();
        repo.Write(".gitignore", "*.log\n");
        repo.Write("taken.txt", "file\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "files");
        await using var api = await Api.StartAsync(repo);
        var nested = Path.Combine(repo.Path, "nested");
        Directory.CreateDirectory(nested);
        await GitTestRepo.RunAsync(nested, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(nested, "inner.txt"), "inner");
        var outside = Path.Combine(repo.Root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");
        TestOs.LinkFolder(Path.Combine(repo.Path, "link"), outside);
        repo.Write("ignored.log", "log");
        repo.Write("README.md", "# staged\n");
        await repo.GitAsync("add", "README.md");
        File.Delete(Path.Combine(repo.Path, "taken.txt"));
        repo.Write("taken.txt/new.txt", "new");
        repo.Write(AppFile, "edited\n");

        foreach (var (path, code) in new[]
        {
            ("../outside/secret.txt", "invalid_path"),
            (Path.Combine(outside, "secret.txt"), "invalid_path"),
            ("link/secret.txt", "invalid_path"),
            ("nested/inner.txt", "nested_repository"),
            ("nested", "nested_repository"),
            ("README.md", "not_changed"),
            ("ignored.log", "not_changed"),
            ("src", "not_changed"),
            ("taken.txt", "in_the_way"),
        })
        {
            var (status, body) = await api.DiscardAsync(AppFile, path);
            Assert.True((int)status is 400 or 409, $"{path}: {status}");
            Assert.Equal((path, code), (path, body.GetProperty("code").GetString()));
        }

        Assert.Equal("edited\n", File.ReadAllText(Path.Combine(repo.Path, AppFile)));
        Assert.Equal("# staged\n", File.ReadAllText(Path.Combine(repo.Path, "README.md")));
        Assert.True(File.Exists(Path.Combine(outside, "secret.txt")));
        Assert.True(File.Exists(Path.Combine(nested, "inner.txt")));
        Assert.True(File.Exists(Path.Combine(repo.Path, "ignored.log")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(api.Bin));
        Directory.Delete(Path.Combine(repo.Path, "link"));
    }

    [Fact]
    public async Task Discard_refuses_a_conflicted_file()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("switch", "-q", "-c", "other");
        repo.Write(AppFile, "other\n");
        await repo.GitAsync("commit", "-q", "-am", "other");
        await repo.GitAsync("switch", "-q", "main");
        repo.Write(AppFile, "main\n");
        await repo.GitAsync("commit", "-q", "-am", "main");
        await GitRunner.RunAsync(repo.Path, ["merge", "other"], ct: TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<GitOperationException>(() => Service().DiscardAsync(repo.Path, [AppFile]));

        Assert.Equal("conflicted", error.Code);
        Assert.Contains("<<<<<<<", File.ReadAllText(Path.Combine(repo.Path, AppFile)));
    }

    [Fact]
    public async Task Discard_refuses_a_submodule()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var library = Path.Combine(repo.Root, "library");
        Directory.CreateDirectory(library);
        await GitTestRepo.RunAsync(library, "init", "-q", "-b", "main");
        await GitTestRepo.ConfigureIdentityAsync(library);
        await GitTestRepo.RunAsync(library, "commit", "-q", "--allow-empty", "-m", "library");
        await repo.GitAsync("-c", "protocol.file.allow=always", "submodule", "add", "-q", library, "library");
        await repo.GitAsync("commit", "-q", "-m", "submodule");
        File.WriteAllText(Path.Combine(repo.Path, "library", "new.txt"), "new");

        var error = await Assert.ThrowsAsync<GitOperationException>(() => Service().DiscardAsync(repo.Path, ["library"]));

        Assert.Equal("nested_repository", error.Code);
    }

    [Fact]
    public async Task Removing_a_lock_is_refused_while_an_agent_uses_the_checkout()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await using var api = await Api.StartAsync(repo);
        var lockFile = Path.Combine(repo.Path, ".git", "index.lock");
        File.WriteAllText(lockFile, "");
        File.SetLastWriteTimeUtc(lockFile, DateTime.UtcNow.AddHours(-3));
        var leases = api.Host.App.Services.GetRequiredService<KanbanShift.Modules.Sessions.Contracts.IWorkspaceLeases>();
        Assert.Null(await leases.TryAcquireAsync(repo.Path, "session", "agent", null, TestContext.Current.CancellationToken));

        using var unlock = await api.SendAsync(HttpMethod.Post, "remove-lock");

        Assert.Equal(HttpStatusCode.Conflict, unlock.StatusCode);
        Assert.True(File.Exists(lockFile));
        await leases.ReleaseAsync("agent");
    }

    /// <summary>The user can undo in their own editor at any time, so the app does not refuse it either.</summary>
    [Fact]
    public async Task Discard_works_while_an_agent_uses_the_checkout_and_leaves_its_lease_alone()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await using var api = await Api.StartAsync(repo);
        var before = File.ReadAllText(Path.Combine(repo.Path, AppFile));
        repo.Write(AppFile, "edited\n");
        var leases = api.Host.App.Services.GetRequiredService<KanbanShift.Modules.Sessions.Contracts.IWorkspaceLeases>();
        Assert.Null(await leases.TryAcquireAsync(repo.Path, "session", "agent", null, TestContext.Current.CancellationToken));

        var (status, _) = await api.DiscardAsync(AppFile);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(before, File.ReadAllText(Path.Combine(repo.Path, AppFile)));
        Assert.NotNull(await leases.HolderAsync(repo.Path, TestContext.Current.CancellationToken));
        await leases.ReleaseAsync("agent");
    }

    [Fact]
    public async Task Discard_with_staged_changes_goes_back_to_the_last_commit()
    {
        using var repo = await GitTestRepo.CreateAsync();
        repo.Write("old-name.txt", "a file that keeps its content when it is renamed\n");
        repo.Write("gone.txt", "back\n");
        repo.Write("twice.txt", "same\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "files");
        await using var api = await Api.StartAsync(repo);
        var before = File.ReadAllText(Path.Combine(repo.Path, AppFile));
        repo.Write(AppFile, "staged\n");
        repo.Write("added.txt", "new\n");
        repo.Write("twice.txt", "changed\n");
        await repo.GitAsync("mv", "old-name.txt", "new-name.txt");
        await repo.GitAsync("rm", "-q", "gone.txt");
        await repo.GitAsync("add", "-A");
        repo.Write(AppFile, "staged and edited\n");
        repo.Write("twice.txt", "same\n");
        repo.Write("stays.txt", "untouched\n");
        await repo.GitAsync("add", "stays.txt");

        using var response = await api.SendAsync(HttpMethod.Post, "discard", new
        {
            paths = new[] { AppFile, "added.txt", "new-name.txt", "gone.txt", "twice.txt" },
            includeStaged = true,
        });

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(response.IsSuccessStatusCode, body.ToString());
        Assert.Equal(before, File.ReadAllText(Path.Combine(repo.Path, AppFile)));
        Assert.Equal("back\n", File.ReadAllText(Path.Combine(repo.Path, "gone.txt")));
        Assert.True(File.Exists(Path.Combine(repo.Path, "old-name.txt")));
        Assert.False(File.Exists(Path.Combine(repo.Path, "new-name.txt")));
        Assert.Equal("new\n", File.ReadAllText(Path.Combine(api.Bin, "added.txt")));
        Assert.Equal(["stays.txt staged"], body.GetProperty("status").GetProperty("files").EnumerateArray()
            .Select(f => $"{f.GetProperty("path").GetString()} {f.GetProperty("kind").GetString()}"));
    }

    [Fact]
    public async Task Discard_with_staged_changes_refuses_a_file_without_changes_and_unstages_nothing()
    {
        using var repo = await GitTestRepo.CreateAsync();
        repo.Write("README.md", "# staged\n");
        await repo.GitAsync("add", "README.md");

        var error = await Assert.ThrowsAsync<GitOperationException>(() => Service().DiscardAsync(repo.Path, ["README.md", AppFile], includeStaged: true));

        Assert.Equal("not_changed", error.Code);
        Assert.Contains("README.md", await repo.GitAsync("diff", "--cached", "--name-only"));
        Assert.Equal("# staged\n", File.ReadAllText(Path.Combine(repo.Path, "README.md")));
    }

    [Fact]
    public async Task Saving_an_edit_keeps_line_endings_and_the_byte_order_mark_and_works_while_an_agent_runs()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await using var api = await Api.StartAsync(repo);
        var full = Path.Combine(repo.Path, AppFile);
        File.WriteAllText(full, "\uFEFFone\r\ntwo\r\nthree\r\n", new System.Text.UTF8Encoding(false));
        var leases = api.Host.App.Services.GetRequiredService<KanbanShift.Modules.Sessions.Contracts.IWorkspaceLeases>();
        Assert.Null(await leases.TryAcquireAsync(repo.Path, "session", "agent", null, TestContext.Current.CancellationToken));

        using (var saved = await api.SendAsync(HttpMethod.Post, "save-file", new
        {
            paths = new[] { AppFile },
            expected = "\uFEFFone\ntwo\nthree\n",
            content = "\uFEFFone\n2\nnew\nthree\n",
        }))
        {
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        }

        Assert.Equal("\uFEFFone\r\n2\r\nnew\r\nthree\r\n", new System.Text.UTF8Encoding(false).GetString(File.ReadAllBytes(full)));

        // Somebody else wrote the file after the user started: their text stays.
        File.WriteAllText(full, "from the agent\n");
        using var refused = await api.SendAsync(HttpMethod.Post, "save-file", new
        {
            paths = new[] { AppFile },
            expected = "one\n2\nnew\nthree\n",
            content = "mine\n",
        });
        var body = await refused.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("file_changed", body.GetProperty("code").GetString());
        Assert.Equal("from the agent\n", File.ReadAllText(full));
        await leases.ReleaseAsync("agent");
    }

    [Fact]
    public async Task Saving_refuses_paths_outside_the_checkout_git_files_and_files_that_are_not_text()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var service = Service();
        repo.Write("old.txt", "x");
        File.WriteAllBytes(Path.Combine(repo.Path, "old.txt"), [0x63, 0x61, 0x66, 0xE9]);
        var config = File.ReadAllText(Path.Combine(repo.Path, ".git", "config"));

        foreach (var (path, code) in new[]
        {
            ("../outside.txt", "invalid_path"), (".git/config", "invalid_path"), ("missing.txt", "file_changed"), ("old.txt", "not_text"),
        })
        {
            var error = await Assert.ThrowsAsync<GitOperationException>(() => service.SaveFileAsync(repo.Path, path, config, "changed"));
            Assert.Equal(code, error.Code);
        }

        Assert.Equal(config, File.ReadAllText(Path.Combine(repo.Path, ".git", "config")));
        Assert.False(File.Exists(Path.Combine(repo.Path, "missing.txt")));
        Assert.Equal(4, new FileInfo(Path.Combine(repo.Path, "old.txt")).Length);
    }

    [Theory]
    [InlineData("a\nb\n", "a\nc\n", "a\nc\n")]
    [InlineData("a\r\nb\r\n", "a\nx\nb\n", "a\r\nx\r\nb\r\n")]
    [InlineData("a\r\nb\nc\r\nd", "a\nb\nX\nd", "a\r\nb\nX\r\nd")]
    [InlineData("a\r\nb\r\n", "", "")]
    [InlineData("a\r\na\r\n", "a\n", "a\r\n")]
    public void Line_endings_stay_as_they_were(string original, string edited, string expected) =>
        Assert.Equal(expected, GitService.KeepLineEndings(original, edited));

    [Fact]
    public async Task A_file_that_cannot_be_recycled_stays_and_is_reported()
    {
        using var repo = await GitTestRepo.CreateAsync();
        repo.Write("held/open.txt", "in use");
        var full = Path.Combine(repo.Path, "held", "open.txt");

        using (Hold(full))
        {
            var error = await Assert.ThrowsAsync<GitOperationException>(() => Service().DiscardAsync(repo.Path, ["held/open.txt"]));
            Assert.Equal("recycle_failed", error.Code);
            Assert.Contains("open.txt", error.Message);
        }

        Assert.Equal("in use", File.ReadAllText(full));
    }

    /// <summary>An open file cannot be moved on Windows, and a file in a folder that is read-only cannot on macOS.</summary>
    private static IDisposable Hold(string file)
    {
        if (OperatingSystem.IsWindows())
        {
            return File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        return new ReadOnlyFolder(Path.GetDirectoryName(file)!);
    }

    private sealed class ReadOnlyFolder : IDisposable
    {
        private readonly string _folder;

        public ReadOnlyFolder(string folder)
        {
            _folder = folder;
            Set(UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        public void Dispose() => Set(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        private void Set(UnixFileMode mode)
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(_folder, mode);
            }
        }
    }

    [Fact(Skip = "Windows only", SkipUnless = nameof(TestOs.IsWindows), SkipType = typeof(TestOs))]
    public async Task The_real_recycle_bin_receives_the_file()
    {
        using var dir = new TempDir();
        var name = $"kanbanshift-test-{Guid.NewGuid():N}.txt";
        var file = Path.Combine(dir.Path, name);
        var sibling = Path.Combine(dir.Path, "kept.txt");
        File.WriteAllText(file, "recycled");
        File.WriteAllText(sibling, "kept");

        Assert.Empty(await RecycleBin.MoveAsync([file]));
        Assert.False(File.Exists(file));
        Assert.True(File.Exists(sibling));

        // "$I…" holds the original path of "$R…". Remove only this test's own pair again.
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        var bin = Path.Combine(Path.GetPathRoot(file)!, "$Recycle.Bin", sid);
        var info = Directory.EnumerateFiles(bin, "$I*.txt").Single(i => System.Text.Encoding.Unicode.GetString(File.ReadAllBytes(i)).Contains(name, StringComparison.Ordinal));
        var recycled = Path.Combine(bin, "$R" + Path.GetFileName(info)[2..]);
        Assert.Equal("recycled", File.ReadAllText(recycled));
        File.Delete(recycled);
        File.Delete(info);
    }
}
