using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Realtime;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.Git;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanShift.Tests;

public class GitPerfAndWatcherTests
{
    [Fact]
    public async Task Warm_cache_file_diff_spawns_at_most_one_git_for_tracked_and_zero_for_untracked()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        repo.Write("src/app.txt", "one\nTWO\nthree\n");
        await repo.GitAsync("mv", "README.md", "READ.md");
        repo.Write("notes.txt", "brand new untracked\n");

        var cache = new WorkspaceGitCache();
        var git = new GitService(new SecretRedactor(), cache);
        var diff = new GitDiffService(cache);

        // Warm cache through normal status read (Working tree mode).
        _ = await git.GetStatusAsync(repo.Path);

        var trackedSpawns = new ConcurrentBag<string>();
        using (GitRunner.TrackSpawns((_, args) => trackedSpawns.Add(string.Join(' ', args))))
        {
            var tracked = await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "src/app.txt");
            Assert.Contains("+TWO", tracked.Patch, StringComparison.Ordinal);
            Assert.False(tracked.Untracked);
        }

        Assert.True(trackedSpawns.Count <= 1, $"Expected <= 1 git spawn for warm tracked diff, got {trackedSpawns.Count}: {string.Join("; ", trackedSpawns)}");

        var renamedSpawns = new ConcurrentBag<string>();
        using (GitRunner.TrackSpawns((_, args) => renamedSpawns.Add(string.Join(' ', args))))
        {
            var renamed = await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "READ.md");
            Assert.Equal("README.md", renamed.OldPath);
        }

        Assert.True(renamedSpawns.Count <= 1, $"Expected <= 1 git spawn for warm renamed diff, got {renamedSpawns.Count}: {string.Join("; ", renamedSpawns)}");

        var untrackedSpawns = new ConcurrentBag<string>();
        using (GitRunner.TrackSpawns((_, args) => untrackedSpawns.Add(string.Join(' ', args))))
        {
            var untracked = await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "notes.txt");
            Assert.True(untracked.Untracked);
            Assert.Contains("+brand new untracked", untracked.Patch, StringComparison.Ordinal);
        }

        Assert.Empty(untrackedSpawns);
    }

    [Fact]
    public async Task Warm_cache_base_mode_file_diff_spawns_at_most_one_git_for_tracked_and_zero_for_untracked()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        await repo.GitAsync("switch", "-q", "-c", "feature/perf");
        repo.Write("src/app.txt", "one\nUPDATED\nthree\n");
        await repo.GitAsync("add", "src/app.txt");
        await repo.GitAsync("commit", "-q", "-m", "branch edit");
        repo.Write("scratch.txt", "untracked line\n");

        var cache = new WorkspaceGitCache();
        var diff = new GitDiffService(cache);

        // Warm Base-mode metadata (HEAD, default base, merge-base, rename map, untracked set).
        var summary = await diff.GetSummaryAsync(repo.Path, DiffMode.Base, "main");
        Assert.Contains(summary.Files, f => f.Path == "src/app.txt");
        Assert.Contains("scratch.txt", summary.Untracked);

        var trackedSpawns = 0;
        using (GitRunner.TrackSpawns((_, _) => Interlocked.Increment(ref trackedSpawns)))
        {
            var tracked = await diff.GetFileDiffAsync(repo.Path, DiffMode.Base, "main", "src/app.txt");
            Assert.Contains("+UPDATED", tracked.Patch, StringComparison.Ordinal);
        }

        Assert.True(trackedSpawns <= 1, $"Expected <= 1 git spawn in warm base mode, got {trackedSpawns}");

        var untrackedSpawns = 0;
        using (GitRunner.TrackSpawns((_, _) => Interlocked.Increment(ref untrackedSpawns)))
        {
            var untracked = await diff.GetFileDiffAsync(repo.Path, DiffMode.Base, "main", "scratch.txt");
            Assert.True(untracked.Untracked);
            Assert.Contains("+untracked line", untracked.Patch, StringComparison.Ordinal);
        }

        Assert.Equal(0, untrackedSpawns);
    }

    [Fact]
    public async Task Ignored_env_file_cannot_be_read_even_if_client_claims_untracked_or_force()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        repo.Write(".gitignore", ".env\n");
        await repo.GitAsync("add", ".gitignore");
        await repo.GitAsync("commit", "-q", "-m", "ignore env");
        repo.Write(".env", "SUPER_SECRET_TOKEN=top-secret-12345\n");
        repo.Write("visible.txt", "public untracked\n");

        var cache = new WorkspaceGitCache();
        var git = new GitService(new SecretRedactor(), cache);
        var diff = new GitDiffService(cache);

        // Warm cache so untracked set is populated server-side.
        var status = await git.GetStatusAsync(repo.Path);
        Assert.DoesNotContain(status.Files, f => f.Path == ".env");

        var direct = await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, ".env", force: true);
        Assert.False(direct.Untracked);
        Assert.DoesNotContain("top-secret-12345", direct.Patch, StringComparison.Ordinal);
        Assert.Equal("", direct.Patch);

        // Verify over HTTP too, even if a malicious client sends ?untracked=true&force=true.
        await using var host = await HostFixture.StartAsync();
        var (cookie, csrf) = await host.LoginAsync();

        using var addProject = await SendAsync(host, cookie, csrf, HttpMethod.Post, "/api/projects", new { path = repo.Path });
        addProject.EnsureSuccessStatusCode();
        var projectId = (await addProject.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        using var statusRes = await SendAsync(host, cookie, csrf, HttpMethod.Get, $"/api/projects/{projectId}/git/status");
        statusRes.EnsureSuccessStatusCode();

        using var envRes = await SendAsync(
            host,
            cookie,
            csrf,
            HttpMethod.Get,
            $"/api/projects/{projectId}/git/diff/file?mode=current&path=.env&untracked=true&force=true");
        Assert.Equal(HttpStatusCode.OK, envRes.StatusCode);
        var envBody = await envRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(envBody.GetProperty("untracked").GetBoolean());
        Assert.Equal("", envBody.GetProperty("patch").GetString());
    }

    [Fact]
    public async Task Force_true_loads_large_diff_above_line_threshold_on_demand()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var bigContent = string.Join('\n', Enumerable.Range(1, GitDiffService.MaxPatchLines + 120).Select(i => $"line-{i}")) + "\n";
        repo.Write("huge.txt", bigContent);

        var cache = new WorkspaceGitCache();
        var diff = new GitDiffService(cache);

        var capped = await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "huge.txt", force: false);
        Assert.True(capped.TooLarge);
        Assert.Equal("", capped.Patch);
        Assert.Equal(GitDiffService.MaxPatchLines + 120, capped.Lines);

        var forced = await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "huge.txt", force: true);
        Assert.False(forced.TooLarge);
        Assert.Contains("+line-1", forced.Patch, StringComparison.Ordinal);
        Assert.Contains($"+line-{GitDiffService.MaxPatchLines + 120}", forced.Patch, StringComparison.Ordinal);

        // Also verify HTTP ?force=true.
        await using var host = await HostFixture.StartAsync();
        var (cookie, csrf) = await host.LoginAsync();
        using var addProject = await SendAsync(host, cookie, csrf, HttpMethod.Post, "/api/projects", new { path = repo.Path });
        var projectId = (await addProject.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        using var defaultRes = await SendAsync(host, cookie, csrf, HttpMethod.Get, $"/api/projects/{projectId}/git/diff/file?path=huge.txt");
        var defaultJson = await defaultRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(defaultJson.GetProperty("tooLarge").GetBoolean());

        using var forcedRes = await SendAsync(host, cookie, csrf, HttpMethod.Get, $"/api/projects/{projectId}/git/diff/file?path=huge.txt&force=true");
        var forcedJson = await forcedRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(forcedJson.GetProperty("tooLarge").GetBoolean());
        Assert.Contains("+line-1", forcedJson.GetProperty("patch").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Coalescer_shares_the_result_with_a_waiter_that_joins_during_factory_start()
    {
        var cache = new WorkspaceGitCache();
        var workspace = Path.Combine(Path.GetTempPath(), "ks-coalesce-test");
        Task<string>? joined = null;

        var first = cache.CoalesceAsync(workspace, "op:shared", _ =>
        {
            // Join before the factory returns its task, while the operation is already visible in the cache.
            joined = cache.CoalesceAsync(workspace, "op:shared", _ => Task.FromResult("duplicate"), CancellationToken.None);
            return Task.FromResult("shared");
        });

        Assert.Equal("shared", await first);
        Assert.NotNull(joined);
        Assert.Equal("shared", await joined);
    }

    [Fact]
    public async Task Coalescer_shares_inflight_work_and_cancels_underlying_only_when_all_waiters_cancel()
    {
        var cache = new WorkspaceGitCache();
        var workspace = Path.Combine(Path.GetTempPath(), "ks-coalesce-test");
        var started = 0;
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var underlyingCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var cts1 = new CancellationTokenSource();
        using var cts2 = new CancellationTokenSource();

        var first = cache.CoalesceAsync(workspace, "op:shared", async ct =>
        {
            Interlocked.Increment(ref started);
            using var _ = ct.Register(() => underlyingCancelled.TrySetResult());
            return await gate.Task.WaitAsync(ct);
        }, cts1.Token);

        var second = cache.CoalesceAsync(workspace, "op:shared", async ct =>
        {
            Interlocked.Increment(ref started);
            return await gate.Task.WaitAsync(ct);
        }, cts2.Token);

        Assert.Equal(1, Volatile.Read(ref started));

        // Cancelling only the first waiter must cancel the first caller without aborting the shared operation.
        await cts1.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(underlyingCancelled.Task.IsCompleted);

        gate.SetResult("ok");
        Assert.Equal("ok", await second);

        // When the sole waiter cancels, the underlying operation token must cancel immediately.
        var soloCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var soloCts = new CancellationTokenSource();
        var solo = cache.CoalesceAsync<string>(workspace, "op:solo", async ct =>
        {
            using var _ = ct.Register(() => soloCancelled.TrySetResult());
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return "never";
        }, soloCts.Token);

        await soloCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => solo);
        await soloCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Cache_invalidates_immediately_on_write_operations()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        repo.Write("fresh.txt", "hello\n");

        var cache = new WorkspaceGitCache();
        var git = new GitService(new SecretRedactor(), cache);
        var diff = new GitDiffService(cache);

        _ = await git.GetStatusAsync(repo.Path);
        Assert.True(cache.TryGetUntrackedFiles(repo.Path, out var beforeStage));
        Assert.Contains("fresh.txt", beforeStage);

        // Staging invalidates the cache and repopulates fresh status without fresh.txt in untracked.
        _ = await git.StageAsync(repo.Path, ["fresh.txt"]);
        Assert.True(cache.TryGetUntrackedFiles(repo.Path, out var afterStage));
        Assert.DoesNotContain("fresh.txt", afterStage);

        var stagedDiff = await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "fresh.txt");
        Assert.False(stagedDiff.Untracked);
        Assert.Contains("+hello", stagedDiff.Patch, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RepoWatcher_fires_at_least_four_times_during_ten_seconds_of_continuous_writes()
    {
        using var dir = new TempDir();
        var fakeTime = new ManualTimeProvider();
        var hub = new RecordingHubContext();
        using var batcher = new RealtimeBatcher(hub);
        var cache = new WorkspaceGitCache();
        using var watcher = new RepoWatcher(
            new EmptyProjectsFacade(),
            batcher,
            cache,
            fakeTime,
            NullLogger<RepoWatcher>.Instance,
            RepoWatcher.DefaultDebounce,
            RepoWatcher.DefaultMaxWait);

        using var batcherCts = new CancellationTokenSource();
        var batcherTask = batcher.StartAsync(batcherCts.Token);

        try
        {
            using var handle = watcher.WatchWorkspace("proj-1", "wt-1", dir.Path);
            var targetFile = Path.Combine(dir.Path, "src", "stream.cs");

            // Simulate an agent writing continuously every 100 ms for 10 full seconds (10 000 ms).
            for (var elapsedMs = 0; elapsedMs < 10_000; elapsedMs += 100)
            {
                watcher.NotifyChangeForTest(dir.Path, targetFile);
                fakeTime.Advance(TimeSpan.FromMilliseconds(100));
            }

            // Allow final quiet debounce (500 ms) to settle.
            fakeTime.Advance(TimeSpan.FromMilliseconds(600));

            await WaitUntilAsync(() => hub.Events.Count >= 4, TimeSpan.FromSeconds(5));

            var gitEvents = hub.Events.Where(e => e.Type == RepoWatcher.ChangedEvent).ToList();
            Assert.True(gitEvents.Count >= 4, $"Expected >= 4 GitChanged events during 10s continuous writes, got {gitEvents.Count}.");
            Assert.All(gitEvents, e =>
            {
                Assert.Equal("proj-1", e.ProjectId);
                Assert.Equal("wt-1", e.Payload.GetProperty("workspaceId").GetString());
                Assert.Equal("src/stream.cs", Assert.Single(e.Payload.GetProperty("paths").EnumerateArray()).GetString());
            });

            var previousCount = hub.Events.Count;
            watcher.NotifyChangeForTest(dir.Path, Path.Combine(dir.Path, ".git", "index"));
            fakeTime.Advance(TimeSpan.FromMilliseconds(600));
            await WaitUntilAsync(() => hub.Events.Count > previousCount, TimeSpan.FromSeconds(5));
            var payload = hub.Events.Last().Payload;
            Assert.True(!payload.TryGetProperty("paths", out var paths) || paths.ValueKind == JsonValueKind.Null);
        }
        finally
        {
            await batcherCts.CancelAsync();
            await batcher.StopAsync(CancellationToken.None);
            await batcherTask;
        }
    }

    [Fact]
    public async Task RepoWatcher_watches_ticket_worktrees_emits_workspaceId_and_releases_when_closed()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        using var worktreeParent = new TempDir();
        var worktreePath = Path.Combine(worktreeParent.Path, "PROJ-42");
        await repo.GitAsync("worktree", "add", "-q", "-b", "PROJ-42-perf", worktreePath, "main");

        var hub = new RecordingHubContext();
        using var batcher = new RealtimeBatcher(hub);
        var cache = new WorkspaceGitCache();
        using var watcher = new RepoWatcher(
            new EmptyProjectsFacade(),
            batcher,
            cache,
            TimeProvider.System,
            NullLogger<RepoWatcher>.Instance,
            debounce: TimeSpan.FromMilliseconds(80),
            maxWait: TimeSpan.FromMilliseconds(300));

        await batcher.StartAsync(CancellationToken.None);

        try
        {
            var handle = watcher.WatchWorkspace("proj-1", "ticket-42", worktreePath);
            Assert.True(watcher.IsWatchingWorkspace("proj-1", "ticket-42"));

            // Prime cache and verify worktree file write invalidates cache and emits workspaceId.
            var git = new GitService(new SecretRedactor(), cache);
            await PrimeCacheUntilQuietAsync(git, cache, worktreePath);
            Assert.True(cache.TryGetUntrackedFiles(worktreePath, out _));
            hub.Events.Clear();

            File.WriteAllText(Path.Combine(worktreePath, "worktree-change.txt"), "hello from worktree\n");

            await WaitUntilAsync(
                () => hub.Events.Any(e => e.Type == RepoWatcher.ChangedEvent && e.Payload.GetProperty("workspaceId").GetString() == "ticket-42"),
                TimeSpan.FromSeconds(5));

            var evt = hub.Events.First(e => e.Type == RepoWatcher.ChangedEvent && e.Payload.GetProperty("workspaceId").GetString() == "ticket-42");
            Assert.Equal("proj-1", evt.ProjectId);
            Assert.Equal("ticket-42", evt.Payload.GetProperty("workspaceId").GetString());
            Assert.False(cache.TryGetUntrackedFiles(worktreePath, out _));

            // Releasing the handle must detach the watcher cleanly.
            handle.Dispose();
            Assert.False(watcher.IsWatchingWorkspace("proj-1", "ticket-42"));
        }
        finally
        {
            await batcher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RepoWatcher_pushes_TicketDiffStatsChanged_for_ticket_worktree_without_touching_cache_or_project_root()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        using var worktreeParent = new TempDir();
        var worktreePath = Path.Combine(worktreeParent.Path, "PROJ-77");
        await repo.GitAsync("worktree", "add", "-q", "-b", "PROJ-77-stats", worktreePath, "main");

        var hub = new RecordingHubContext();
        using var batcher = new RealtimeBatcher(hub);
        var cache = new WorkspaceGitCache();
        using var watcher = new RepoWatcher(
            new EmptyProjectsFacade(),
            batcher,
            cache,
            TimeProvider.System,
            NullLogger<RepoWatcher>.Instance,
            debounce: TimeSpan.FromMilliseconds(80),
            maxWait: TimeSpan.FromMilliseconds(250));

        await batcher.StartAsync(CancellationToken.None);

        try
        {
            using var projectHandle = watcher.WatchWorkspace("proj-1", "proj-1", repo.Path);
            using var ticketHandle = watcher.WatchWorkspace("proj-1", "ticket-77", worktreePath);

            // Modify tracked file (+2 -1) and add untracked file (+3 lines).
            File.WriteAllText(Path.Combine(worktreePath, "src", "app.txt"), "one\nTWO-A\nTWO-B\nthree\n");
            File.WriteAllText(Path.Combine(worktreePath, "new-notes.txt"), "a\nb\nc\n");

            await WaitUntilAsync(
                () => hub.Events.Any(e => e.Type == RepoWatcher.TicketDiffStatsChangedEvent && e.TicketId == "ticket-77"),
                TimeSpan.FromSeconds(5));

            var statsEvt = hub.Events.Last(e => e.Type == RepoWatcher.TicketDiffStatsChangedEvent && e.TicketId == "ticket-77");
            Assert.Equal("proj-1", statsEvt.ProjectId);
            Assert.Equal("ticket-77", statsEvt.TicketId);
            Assert.Equal("proj-1", statsEvt.Payload.GetProperty("projectId").GetString());
            Assert.Equal("ticket-77", statsEvt.Payload.GetProperty("ticketId").GetString());
            Assert.Equal(2, statsEvt.Payload.GetProperty("filesChanged").GetInt32());
            Assert.Equal(5, statsEvt.Payload.GetProperty("linesAdded").GetInt32());
            Assert.Equal(1, statsEvt.Payload.GetProperty("linesRemoved").GetInt32());

            // Lightweight diff stats must never populate WorkspaceGitCache untracked state.
            Assert.False(cache.TryGetUntrackedFiles(worktreePath, out _));

            // Main project root changes (workspaceId == projectId) emit GitChanged, not TicketDiffStatsChanged.
            File.WriteAllText(Path.Combine(repo.Path, "root-change.txt"), "main repo edit\n");
            await WaitUntilAsync(
                () => hub.Events.Any(e => e.Type == RepoWatcher.ChangedEvent && e.Payload.GetProperty("workspaceId").GetString() == "proj-1"),
                TimeSpan.FromSeconds(5));
            await Task.Delay(250);
            Assert.DoesNotContain(hub.Events, e => e.Type == RepoWatcher.TicketDiffStatsChangedEvent && e.TicketId == "proj-1");
        }
        finally
        {
            await batcher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void RepoWatcher_ignores_high_churn_build_dirs_but_keeps_source_and_git_refs()
    {
        var root = Path.Combine(Path.GetTempPath(), "ks-ignore-test");

        Assert.True(RepoWatcher.IsIgnoredPath(root, Path.Combine(root, "bin", "Debug", "app.dll")));
        Assert.True(RepoWatcher.IsIgnoredPath(root, Path.Combine(root, "src", "App", "obj", "project.assets.json")));
        Assert.True(RepoWatcher.IsIgnoredPath(root, Path.Combine(root, "web", "dist", "index.js")));
        Assert.True(RepoWatcher.IsIgnoredPath(root, Path.Combine(root, ".artifacts", "publish", "app.exe")));
        Assert.True(RepoWatcher.IsIgnoredPath(root, Path.Combine(root, "crates", "target", "debug", "lib.rlib")));
        Assert.True(RepoWatcher.IsIgnoredPath(root, Path.Combine(root, "web", ".next", "cache", "0.pack")));
        Assert.True(RepoWatcher.IsIgnoredPath(root, Path.Combine(root, "web", "node_modules", "pkg", "index.js")));
        Assert.True(RepoWatcher.IsIgnoredPath(root, Path.Combine(root, ".git", "objects", "ab", "cd1234")));
        Assert.True(RepoWatcher.IsIgnoredPath(root, Path.Combine(root, ".git", "logs", "HEAD")));
        Assert.True(RepoWatcher.IsIgnoredPath(root, Path.Combine(root, ".git", "index.lock")));
        Assert.True(RepoWatcher.IsIgnoredPath(root, Path.Combine(root, ".git", "refs", "kanbanshift", "runs", "x", "snapshot")));
        Assert.True(RepoWatcher.IsIgnoredPath(root, Path.Combine(root, ".git", "worktrees", "3k9f2a-w1", "index")));

        Assert.False(RepoWatcher.IsIgnoredPath(root, Path.Combine(root, "src", "app.cs")));
        Assert.False(RepoWatcher.IsIgnoredPath(root, Path.Combine(root, "src", "binary.cs")));
        Assert.False(RepoWatcher.IsIgnoredPath(root, Path.Combine(root, "src", "object.ts")));
        Assert.False(RepoWatcher.IsIgnoredPath(root, Path.Combine(root, ".git", "HEAD")));
        Assert.False(RepoWatcher.IsIgnoredPath(root, Path.Combine(root, ".git", "index")));
        Assert.False(RepoWatcher.IsIgnoredPath(root, Path.Combine(root, ".git", "worktrees", "PROJ-1", "HEAD")));
        Assert.False(RepoWatcher.IsIgnoredPath(root, Path.Combine(root, ".git", "refs", "heads", "main")));
    }

    [Fact]
    public async Task Ticket_workspace_diff_uses_warm_cache_with_budget_and_branch_check()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        await using var host = await HostFixture.StartAsync();
        var (cookie, csrf) = await host.LoginAsync();

        var workspaces = host.App.Services.GetRequiredService<IWorkspaces>();
        var worktree = await workspaces.CreateAsync(
            repo.Path,
            "proj123456",
            new WorkspaceRequest("PERF-1", "Warm diff", WorkspaceMode.Worktree, "main", ReuseExisting: false));

        File.WriteAllText(Path.Combine(worktree.Path, "src", "app.txt"), "one\nWORKTREE\nthree\n");
        File.WriteAllText(Path.Combine(worktree.Path, "untracked.txt"), "ticket untracked\n");

        // Warm status for the ticket worktree.
        var status = await workspaces.StatusAsync(worktree.Path);
        Assert.Equal(worktree.Branch, status.Branch);

        var branchSpawns = 0;
        using (GitRunner.TrackSpawns((_, _) => Interlocked.Increment(ref branchSpawns)))
        {
            var currentBranch = await workspaces.CurrentBranchAsync(worktree.Path);
            Assert.Equal(worktree.Branch, currentBranch);
        }

        Assert.Equal(0, branchSpawns);

        var trackedSpawns = 0;
        using (GitRunner.TrackSpawns((_, _) => Interlocked.Increment(ref trackedSpawns)))
        {
            var diff = await workspaces.FileDiffAsync(worktree.Path, "src/app.txt", DiffMode.Current, null);
            Assert.Contains("+WORKTREE", diff.Patch, StringComparison.Ordinal);
        }

        Assert.True(trackedSpawns <= 1, $"Expected <= 1 git spawn for warm worktree tracked diff, got {trackedSpawns}");

        var untrackedSpawns = 0;
        using (GitRunner.TrackSpawns((_, _) => Interlocked.Increment(ref untrackedSpawns)))
        {
            var diff = await workspaces.FileDiffAsync(worktree.Path, "untracked.txt", DiffMode.Current, null);
            Assert.True(diff.Untracked);
            Assert.Contains("+ticket untracked", diff.Patch, StringComparison.Ordinal);
        }

        Assert.Equal(0, untrackedSpawns);
        _ = (cookie, csrf);
    }

    [Fact]
    public async Task RepoWatcher_watches_worktree_external_gitDir_HEAD_and_index_and_ignores_locks_and_fingerprints()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        using var worktreeParent = new TempDir();
        var worktreePath = Path.Combine(worktreeParent.Path, "PROJ-88");
        await repo.GitAsync("worktree", "add", "-q", "-b", "PROJ-88-gitdir", worktreePath, "main");

        Assert.True(WorkspaceGitCache.TryResolveGitDirs(worktreePath, out var gitDir, out _));
        Assert.True(Directory.Exists(gitDir));

        // Unit check filter rules for gitDir watcher (both 1-arg and gitDir-relative 2-arg overloads).
        Assert.True(RepoWatcher.IsRelevantGitDirFile(Path.Combine(gitDir, "HEAD")));
        Assert.True(RepoWatcher.IsRelevantGitDirFile(Path.Combine(gitDir, "index")));
        Assert.True(RepoWatcher.IsRelevantGitDirFile(Path.Combine(gitDir, "ORIG_HEAD")));
        Assert.True(RepoWatcher.IsRelevantGitDirFile(Path.Combine(gitDir, "MERGE_HEAD")));
        Assert.True(RepoWatcher.IsRelevantGitDirFile(Path.Combine(gitDir, "REBASE_HEAD")));
        Assert.True(RepoWatcher.IsRelevantGitDirFile(Path.Combine(gitDir, "logs", "HEAD")));
        Assert.False(RepoWatcher.IsRelevantGitDirFile(Path.Combine(gitDir, "index.lock")));
        Assert.False(RepoWatcher.IsRelevantGitDirFile(Path.Combine(gitDir, "HEAD.lock")));
        Assert.False(RepoWatcher.IsRelevantGitDirFile(Path.Combine(gitDir, "logs", "HEAD.lock")));
        Assert.False(RepoWatcher.IsRelevantGitDirFile(Path.Combine(gitDir, "ks-fp-123456")));
        Assert.False(RepoWatcher.IsRelevantGitDirFile(Path.Combine(gitDir, "COMMIT_EDITMSG")));
        Assert.False(RepoWatcher.IsRelevantGitDirFile(Path.Combine(gitDir, "objects", "HEAD")));
        Assert.False(RepoWatcher.IsRelevantGitDirFile(Path.Combine(gitDir, "objects", "ab", "HEAD")));

        Assert.True(RepoWatcher.IsRelevantGitDirFile(gitDir, Path.Combine(gitDir, "HEAD")));
        Assert.True(RepoWatcher.IsRelevantGitDirFile(gitDir, Path.Combine(gitDir, "index")));
        Assert.True(RepoWatcher.IsRelevantGitDirFile(gitDir, Path.Combine(gitDir, "ORIG_HEAD")));
        Assert.True(RepoWatcher.IsRelevantGitDirFile(gitDir, Path.Combine(gitDir, "MERGE_HEAD")));
        Assert.True(RepoWatcher.IsRelevantGitDirFile(gitDir, Path.Combine(gitDir, "REBASE_HEAD")));
        Assert.True(RepoWatcher.IsRelevantGitDirFile(gitDir, Path.Combine(gitDir, "logs", "HEAD")));
        Assert.False(RepoWatcher.IsRelevantGitDirFile(gitDir, Path.Combine(gitDir, "logs", "refs", "heads", "main")));
        Assert.False(RepoWatcher.IsRelevantGitDirFile(gitDir, Path.Combine(gitDir, "logs", "HEAD.lock")));
        Assert.False(RepoWatcher.IsRelevantGitDirFile(gitDir, Path.Combine(gitDir, "objects", "HEAD")));
        Assert.False(RepoWatcher.IsRelevantGitDirFile(gitDir, Path.Combine(gitDir, "objects", "ab", "cd1234")));
        Assert.False(RepoWatcher.IsRelevantGitDirFile(gitDir, Path.Combine(gitDir, "ks-fp-123456")));

        var hub = new RecordingHubContext();
        using var batcher = new RealtimeBatcher(hub);
        var cache = new WorkspaceGitCache();
        using var watcher = new RepoWatcher(
            new EmptyProjectsFacade(),
            batcher,
            cache,
            TimeProvider.System,
            NullLogger<RepoWatcher>.Instance,
            debounce: TimeSpan.FromMilliseconds(60),
            maxWait: TimeSpan.FromMilliseconds(200));

        await batcher.StartAsync(CancellationToken.None);

        try
        {
            using var mainHandle = watcher.WatchWorkspace("proj-1", "proj-1", repo.Path);
            using var worktreeHandle = watcher.WatchWorkspace("proj-1", "ticket-88", worktreePath);

            Assert.False(watcher.HasGitDirWatcherForTest(repo.Path));
            Assert.True(watcher.HasGitDirWatcherForTest(worktreePath));

            // Prime cache and verify ignored ks-fp-* / *.lock files inside external gitDir do not invalidate cache or emit GitChanged.
            var git = new GitService(new SecretRedactor(), cache);
            await PrimeCacheUntilQuietAsync(git, cache, worktreePath);
            Assert.True(cache.TryGetUntrackedFiles(worktreePath, out _));
            hub.Events.Clear();

            var fpTmp = Path.Combine(gitDir, "ks-fp-test-tmp");
            var lockTmp = Path.Combine(gitDir, "index.lock");
            File.WriteAllText(fpTmp, "tmp");
            File.WriteAllText(lockTmp, "lock");
            File.Delete(fpTmp);
            File.Delete(lockTmp);

            await Task.Delay(250);
            Assert.True(cache.TryGetUntrackedFiles(worktreePath, out _));
            Assert.DoesNotContain(hub.Events, e => e.Type == RepoWatcher.ChangedEvent && e.TicketId == "ticket-88");

            // Create a file and let its initial worktree event settle, then stage it (mutates ONLY external gitDir/index).
            File.WriteAllText(Path.Combine(worktreePath, "staged-only.txt"), "stage me\n");
            await WaitUntilAsync(
                () => hub.Events.Any(e => e.Type == RepoWatcher.ChangedEvent && e.TicketId == "ticket-88"),
                TimeSpan.FromSeconds(5));

            await Task.Delay(150);
            _ = await git.GetStatusAsync(worktreePath);
            Assert.True(cache.TryGetUntrackedFiles(worktreePath, out _));
            var countBeforeStage = hub.Events.Count(e => e.Type == RepoWatcher.ChangedEvent && e.TicketId == "ticket-88");

            await GitTestRepo.RunAsync(worktreePath, "add", "staged-only.txt");

            await WaitUntilAsync(
                () => hub.Events.Count(e => e.Type == RepoWatcher.ChangedEvent && e.TicketId == "ticket-88") > countBeforeStage,
                TimeSpan.FromSeconds(5));

            var stageEvent = hub.Events.Last(e => e.Type == RepoWatcher.ChangedEvent && e.TicketId == "ticket-88");
            Assert.False(cache.TryGetUntrackedFiles(worktreePath, out _));
            Assert.True(!stageEvent.Payload.TryGetProperty("paths", out var stagePaths) || stagePaths.ValueKind == JsonValueKind.Null);

            // Committing staged changes mutates external gitDir/index and must trigger GitChanged immediately.
            await Task.Delay(150);
            var countBeforeCommit = hub.Events.Count(e => e.Type == RepoWatcher.ChangedEvent && e.TicketId == "ticket-88");
            await GitTestRepo.RunAsync(worktreePath, "commit", "-q", "-m", "worktree commit");

            await WaitUntilAsync(
                () => hub.Events.Count(e => e.Type == RepoWatcher.ChangedEvent && e.TicketId == "ticket-88") > countBeforeCommit,
                TimeSpan.FromSeconds(5));

            var commitEvent = hub.Events.Last(e => e.Type == RepoWatcher.ChangedEvent && e.TicketId == "ticket-88");
            Assert.True(!commitEvent.Payload.TryGetProperty("paths", out var commitPaths) || commitPaths.ValueKind == JsonValueKind.Null);

            // Detaching HEAD mutates external gitDir/HEAD and must also trigger GitChanged immediately.
            await Task.Delay(150);
            var countBeforeCheckout = hub.Events.Count(e => e.Type == RepoWatcher.ChangedEvent && e.TicketId == "ticket-88");
            await GitTestRepo.RunAsync(worktreePath, "checkout", "--detach", "-q", "HEAD");

            await WaitUntilAsync(
                () => hub.Events.Count(e => e.Type == RepoWatcher.ChangedEvent && e.TicketId == "ticket-88") > countBeforeCheckout,
                TimeSpan.FromSeconds(5));

            var checkoutEvent = hub.Events.Last(e => e.Type == RepoWatcher.ChangedEvent && e.TicketId == "ticket-88");
            Assert.True(!checkoutEvent.Payload.TryGetProperty("paths", out var checkoutPaths) || checkoutPaths.ValueKind == JsonValueKind.Null);
        }
        finally
        {
            await batcher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RepoWatcher_external_worktree_catches_post_racy_commit_and_soft_reset_and_cleans_up_on_dispose()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        using var worktreeParent = new TempDir();
        var worktreePath = Path.Combine(worktreeParent.Path, "PROJ-89");
        await repo.GitAsync("worktree", "add", "-q", "-b", "PROJ-89-racy", worktreePath, "main");

        var hub = new RecordingHubContext();
        using var batcher = new RealtimeBatcher(hub);
        var cache = new WorkspaceGitCache();
        var watcher = new RepoWatcher(
            new EmptyProjectsFacade(),
            batcher,
            cache,
            TimeProvider.System,
            NullLogger<RepoWatcher>.Instance,
            debounce: TimeSpan.FromMilliseconds(60),
            maxWait: TimeSpan.FromMilliseconds(200));

        await batcher.StartAsync(CancellationToken.None);

        try
        {
            var handle = watcher.WatchWorkspace("proj-1", "ticket-89", worktreePath);
            Assert.True(watcher.HasGitDirWatcherForTest(worktreePath));

            // Stage a new file, then wait >1.1s so the index entry is past Git's 1s racy-git window.
            File.WriteAllText(Path.Combine(worktreePath, "racy.txt"), "staged before sleep\n");
            await GitTestRepo.RunAsync(worktreePath, "add", "racy.txt");
            await WaitUntilAsync(
                () => hub.Events.Any(e => e.Type == RepoWatcher.ChangedEvent && e.TicketId == "ticket-89"),
                TimeSpan.FromSeconds(5));

            await Task.Delay(1200);

            var git = new GitService(new SecretRedactor(), cache);
            _ = await git.GetStatusAsync(worktreePath);
            Assert.True(cache.TryGetUntrackedFiles(worktreePath, out _));
            var countBeforeCommit = hub.Events.Count(e => e.Type == RepoWatcher.ChangedEvent && e.TicketId == "ticket-89");

            // Post-racy-git commit touches logs/HEAD inside external gitDir without touching gitDir/HEAD or gitDir/index.
            await GitTestRepo.RunAsync(worktreePath, "commit", "-q", "-m", "post-racy commit");

            await WaitUntilAsync(
                () => hub.Events.Count(e => e.Type == RepoWatcher.ChangedEvent && e.TicketId == "ticket-89") > countBeforeCommit,
                TimeSpan.FromSeconds(5));
            Assert.False(cache.TryGetUntrackedFiles(worktreePath, out _));

            // git reset --soft HEAD~1 touches ORIG_HEAD and logs/HEAD inside external gitDir without touching index or HEAD.
            await Task.Delay(250);
            _ = await git.GetStatusAsync(worktreePath);
            Assert.True(cache.TryGetUntrackedFiles(worktreePath, out _));
            var countBeforeSoftReset = hub.Events.Count(e => e.Type == RepoWatcher.ChangedEvent && e.TicketId == "ticket-89");

            await GitTestRepo.RunAsync(worktreePath, "reset", "--soft", "HEAD~1");

            await WaitUntilAsync(
                () => hub.Events.Count(e => e.Type == RepoWatcher.ChangedEvent && e.TicketId == "ticket-89") > countBeforeSoftReset,
                TimeSpan.FromSeconds(5));
            Assert.False(cache.TryGetUntrackedFiles(worktreePath, out _));

            // Calling Dispose() directly without StopAsync() must clean up all watches even while handles remain open.
            Assert.True(watcher.IsWatchingWorkspace("proj-1", "ticket-89"));
            watcher.Dispose();
            Assert.False(watcher.IsWatchingWorkspace("proj-1", "ticket-89"));
            handle.Dispose();
        }
        finally
        {
            watcher.Dispose();
            await batcher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RepoWatcher_delivers_ticket_GitChanged_only_to_ticket_group_while_keeping_project_stats()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        using var worktreeParent = new TempDir();
        var wt1 = Path.Combine(worktreeParent.Path, "PROJ-91");
        var wt2 = Path.Combine(worktreeParent.Path, "PROJ-92");
        await repo.GitAsync("worktree", "add", "-q", "-b", "PROJ-91-scope", wt1, "main");
        await repo.GitAsync("worktree", "add", "-q", "-b", "PROJ-92-scope", wt2, "main");

        var hub = new RecordingHubContext();
        using var batcher = new RealtimeBatcher(hub);
        var cache = new WorkspaceGitCache();
        using var watcher = new RepoWatcher(
            new EmptyProjectsFacade(),
            batcher,
            cache,
            TimeProvider.System,
            NullLogger<RepoWatcher>.Instance,
            debounce: TimeSpan.FromMilliseconds(60),
            maxWait: TimeSpan.FromMilliseconds(200));

        await batcher.StartAsync(CancellationToken.None);

        try
        {
            using var projectHandle = watcher.WatchWorkspace("proj-1", "proj-1", repo.Path);
            using var ticket1Handle = watcher.WatchWorkspace("proj-1", "ticket-91", wt1);
            using var ticket2Handle = watcher.WatchWorkspace("proj-1", "ticket-92", wt2);

            File.WriteAllText(Path.Combine(wt1, "scoped.txt"), "only ticket 91\n");

            await WaitUntilAsync(
                () => hub.Deliveries.Any(d => d.Envelope.Type == RepoWatcher.ChangedEvent && d.Group == AppHub.TicketGroup("ticket-91"))
                    && hub.Deliveries.Any(d => d.Envelope.Type == RepoWatcher.TicketDiffStatsChangedEvent && d.Group == AppHub.ProjectGroup("proj-1")),
                TimeSpan.FromSeconds(5));

            var ticketChanged = hub.Deliveries
                .Where(d => d.Envelope.Type == RepoWatcher.ChangedEvent && d.Envelope.Payload.GetProperty("workspaceId").GetString() == "ticket-91")
                .ToList();
            Assert.NotEmpty(ticketChanged);
            Assert.All(ticketChanged, d =>
            {
                Assert.Equal(AppHub.TicketGroup("ticket-91"), d.Group);
                Assert.Equal("proj-1", d.Envelope.ProjectId);
                Assert.Equal("ticket-91", d.Envelope.TicketId);
                Assert.Equal("ticket-91", d.Envelope.Payload.GetProperty("ticketId").GetString());
                Assert.Equal("ticket-91", d.Envelope.Payload.GetProperty("workspaceId").GetString());
            });

            // Ticket worktree GitChanged must NEVER broadcast to project group or unrelated tickets.
            Assert.DoesNotContain(
                hub.Deliveries,
                d => d.Envelope.Type == RepoWatcher.ChangedEvent
                    && d.Envelope.Payload.GetProperty("workspaceId").GetString() == "ticket-91"
                    && (d.Group == AppHub.ProjectGroup("proj-1") || d.Group == AppHub.TicketGroup("ticket-92")));

            // Project-level TicketDiffStatsChanged stays delivered to both project and ticket groups.
            Assert.Contains(
                hub.Deliveries,
                d => d.Envelope.Type == RepoWatcher.TicketDiffStatsChangedEvent
                    && d.Group == AppHub.ProjectGroup("proj-1")
                    && d.Envelope.TicketId == "ticket-91");
            Assert.Contains(
                hub.Deliveries,
                d => d.Envelope.Type == RepoWatcher.TicketDiffStatsChangedEvent
                    && d.Group == AppHub.TicketGroup("ticket-91")
                    && d.Envelope.TicketId == "ticket-91");

            // Main project root edits still deliver GitChanged to project group without a ticketId.
            File.WriteAllText(Path.Combine(repo.Path, "main-edit.txt"), "root change\n");
            await WaitUntilAsync(
                () => hub.Deliveries.Any(d => d.Envelope.Type == RepoWatcher.ChangedEvent && d.Group == AppHub.ProjectGroup("proj-1")),
                TimeSpan.FromSeconds(5));

            var projectChanged = hub.Deliveries.Last(d => d.Envelope.Type == RepoWatcher.ChangedEvent && d.Group == AppHub.ProjectGroup("proj-1"));
            Assert.Equal("proj-1", projectChanged.Envelope.ProjectId);
            Assert.Null(projectChanged.Envelope.TicketId);
            Assert.Equal("proj-1", projectChanged.Envelope.Payload.GetProperty("workspaceId").GetString());
        }
        finally
        {
            await batcher.StopAsync(CancellationToken.None);
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HostFixture f,
        string cookie,
        string csrf,
        HttpMethod method,
        string path,
        object? body = null)
    {
        using var c = f.Client();
        var req = new HttpRequestMessage(method, path);

        if (body is not null)
        {
            req.Content = JsonContent.Create(body);
        }

        req.Headers.Add("Cookie", cookie);
        req.Headers.Add("Origin", f.Origin);
        req.Headers.Add(LocalSecurityMiddleware.CsrfHeader, csrf);
        return await c.SendAsync(req);
    }

    // macOS can report the creation of the worktree a moment after the watch started, so prime until nothing arrives any more.
    private static async Task PrimeCacheUntilQuietAsync(GitService git, WorkspaceGitCache cache, string worktreePath)
    {
        var priming = DateTime.UtcNow;
        do
        {
            _ = await git.GetStatusAsync(worktreePath);
            await Task.Delay(250);
        }
        while (!cache.TryGetUntrackedFiles(worktreePath, out _) && DateTime.UtcNow - priming < TimeSpan.FromSeconds(5));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.True(condition(), "Timed out waiting for condition.");
    }

    private sealed class EmptyProjectsFacade : IProjectsFacade
    {
        public Task<IReadOnlyList<ProjectDto>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ProjectDto>>([]);

        public Task<ProjectDto?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult<ProjectDto?>(null);
        public Task<AddProjectResult> AddAsync(string path, string? name = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<UpdateProjectResult> UpdateDefaultBaseBranchAsync(string id, string? defaultBaseBranch, CancellationToken ct = default) =>
            throw new NotImplementedException();
        public Task<bool> RemoveAsync(string id, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> MarkOpenedAsync(string id, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class RecordingHubContext : IHubContext<AppHub>
    {
        private readonly RecordingClients _clients = new();

        public ConcurrentQueue<EventEnvelope> Events => _clients.Events;

        public ConcurrentQueue<(string Group, EventEnvelope Envelope)> Deliveries => _clients.Deliveries;

        public IHubClients Clients => _clients;

        public IGroupManager Groups => throw new NotSupportedException();

        private sealed class RecordingClients : IHubClients
        {
            public ConcurrentQueue<EventEnvelope> Events { get; } = new();

            public ConcurrentQueue<(string Group, EventEnvelope Envelope)> Deliveries { get; } = new();

            private readonly RecordingProxy _proxy;

            public RecordingClients() => _proxy = new RecordingProxy(Events, Deliveries, "all");

            public IClientProxy All => _proxy;

            public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => _proxy;

            public IClientProxy Client(string connectionId) => _proxy;

            public IClientProxy Clients(IReadOnlyList<string> connectionIds) => _proxy;

            public IClientProxy Group(string groupName) => new RecordingProxy(Events, Deliveries, groupName);

            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) =>
                new RecordingProxy(Events, Deliveries, groupName);

            public IClientProxy Groups(IReadOnlyList<string> groupNames) => _proxy;

            public IClientProxy User(string userId) => _proxy;

            public IClientProxy Users(IReadOnlyList<string> userIds) => _proxy;
        }

        private sealed class RecordingProxy(
            ConcurrentQueue<EventEnvelope> events,
            ConcurrentQueue<(string Group, EventEnvelope Envelope)> deliveries,
            string groupName) : IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                if (method == "events" && args.Length == 1 && args[0] is IEnumerable<EventEnvelope> batch)
                {
                    foreach (var item in batch)
                    {
                        events.Enqueue(item);
                        deliveries.Enqueue((groupName, item));
                    }
                }

                return Task.CompletedTask;
            }
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<ManualTimer> _timers = [];
        private long _ticks = TimeSpan.FromMinutes(1).Ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            lock (_lock)
            {
                return _ticks;
            }
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return new DateTimeOffset(DateTime.UnixEpoch.Ticks + _ticks, TimeSpan.Zero);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);

            lock (_lock)
            {
                _timers.Add(timer);
            }

            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            long target;

            lock (_lock)
            {
                target = _ticks + delta.Ticks;
            }

            while (true)
            {
                ManualTimer? next = null;
                long nextDue = long.MaxValue;

                lock (_lock)
                {
                    foreach (var timer in _timers)
                    {
                        if (!timer.Disposed && timer.DueTicks <= target && timer.DueTicks < nextDue)
                        {
                            next = timer;
                            nextDue = timer.DueTicks;
                        }
                    }

                    if (next is null)
                    {
                        _ticks = target;
                        return;
                    }

                    _ticks = nextDue;
                    next.ClearDueUnlocked();
                }

                next.Fire();
            }
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public long DueTicks { get; private set; } = long.MaxValue;

            public bool Disposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._lock)
                {
                    if (Disposed)
                    {
                        return false;
                    }

                    DueTicks = dueTime == Timeout.InfiniteTimeSpan
                        ? long.MaxValue
                        : owner._ticks + Math.Max(0, dueTime.Ticks);
                    return true;
                }
            }

            public void ClearDueUnlocked() => DueTicks = long.MaxValue;

            public void Fire() => callback(state);

            public void Dispose()
            {
                lock (owner._lock)
                {
                    Disposed = true;
                    DueTicks = long.MaxValue;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
