using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanShift.Infrastructure.Security;
using Microsoft.AspNetCore.SignalR.Client;

namespace KanbanShift.Tests;

public class GitApiTests
{
    private static async Task<(HostFixture F, string Cookie, string Csrf, string ProjectId)> SetupAsync(GitTestRepo repo)
    {
        var f = await HostFixture.StartAsync();
        var (cookie, csrf) = await f.LoginAsync();

        using var res = await SendAsync(f, cookie, csrf, HttpMethod.Post, "/api/projects", new { path = repo.Path });
        res.EnsureSuccessStatusCode();

        var id = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        return (f, cookie, csrf, id);
    }

    private static async Task<HttpResponseMessage> SendAsync(HostFixture f, string cookie, string csrf, HttpMethod method, string path,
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

    [Fact]
    public async Task Stage_preserves_an_external_index_lock_and_recovers_after_release()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var (f, cookie, csrf, id) = await SetupAsync(repo);
        await using var _ = f;
        var url = $"/api/projects/{id}/git/checkouts";
        using var list = await SendAsync(f, cookie, csrf, HttpMethod.Get, url);
        var checkout = (await list.Content.ReadFromJsonAsync<JsonElement>())[0].GetProperty("id").GetString();
        var path = Path.Combine(repo.Path, ".git", "index.lock");
        repo.Write("src/app.txt", "edited\n");
        File.WriteAllText(path, "other process");
        Task<HttpResponseMessage> Stage() => SendAsync(f, cookie, csrf, HttpMethod.Post, $"{url}/{checkout}/stage", new { paths = new[] { "src/app.txt" } });
        using var blocked = await Stage();
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Contains("index_locked", await blocked.Content.ReadAsStringAsync());
        Assert.Equal("other process", File.ReadAllText(path));
        File.Delete(path);
        using var success = await Stage();
        success.EnsureSuccessStatusCode();
        Assert.Equal("src/app.txt", (await repo.GitAsync("diff", "--cached", "--name-only")).Trim());
    }

    [Fact]
    public async Task Checkout_branch_stash_and_amend_target_the_selected_checkout()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var (f, cookie, csrf, id) = await SetupAsync(repo);
        await using var _ = f;
        var url = $"/api/projects/{id}/git/checkouts";
        using var list = await SendAsync(f, cookie, csrf, HttpMethod.Get, url);
        var main = (await list.Content.ReadFromJsonAsync<JsonElement>())[0].GetProperty("id").GetString();
        var before = (await repo.GitAsync("rev-parse", "HEAD")).Trim();
        using var create = await SendAsync(f, cookie, csrf, HttpMethod.Post, $"{url}/{main}/create", new { branch = "topic/test" });
        create.EnsureSuccessStatusCode();
        var checkout = (await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("checkout");
        Assert.Equal("topic/test", checkout.GetProperty("branch").GetString());
        var endpoint = $"{url}/{checkout.GetProperty("id").GetString()}";
        using var branches = await SendAsync(f, cookie, csrf, HttpMethod.Get, endpoint + "/branches");
        Assert.Contains("topic/test", await branches.Content.ReadAsStringAsync());
        repo.Write("file.txt", "untracked");
        using var saved = await SendAsync(f, cookie, csrf, HttpMethod.Post, endpoint + "/stash", new { message = "Keep changes" });
        saved.EnsureSuccessStatusCode();
        Assert.False(File.Exists(Path.Combine(repo.Path, "file.txt")));
        using var stashes = await SendAsync(f, cookie, csrf, HttpMethod.Get, endpoint + "/stashes");
        var stashSha = (await stashes.Content.ReadFromJsonAsync<JsonElement>())[0].GetProperty("sha").GetString();
        using var applied = await SendAsync(f, cookie, csrf, HttpMethod.Post, endpoint + "/apply-stash", new { stashSha });
        applied.EnsureSuccessStatusCode();
        Assert.Equal("untracked", File.ReadAllText(Path.Combine(repo.Path, "file.txt")));
        Assert.Equal(stashSha, (await repo.GitAsync("rev-parse", "refs/stash")).Trim());
        using var commit = await SendAsync(f, cookie, csrf, HttpMethod.Post, endpoint + "/commit", new { scope = "all", message = "First" });
        commit.EnsureSuccessStatusCode();
        var amendHead = (await repo.GitAsync("rev-parse", "HEAD")).Trim();
        repo.Write("file.txt", "updated");
        using var stale = await SendAsync(f, cookie, csrf, HttpMethod.Post, endpoint + "/commit", new { scope = "all", message = "Reject", amendHead = before });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(amendHead, (await repo.GitAsync("rev-parse", "HEAD")).Trim());
        using var amended = await SendAsync(f, cookie, csrf, HttpMethod.Post, endpoint + "/commit", new { scope = "all", message = "Edited", amendHead });
        amended.EnsureSuccessStatusCode();
        Assert.Equal(before, (await repo.GitAsync("rev-parse", "HEAD^")).Trim());
        Assert.Equal("Edited", (await repo.GitAsync("log", "-1", "--format=%s")).Trim());
        using var switched = await SendAsync(f, cookie, csrf, HttpMethod.Post, endpoint + "/switch", new { branch = "main" });
        switched.EnsureSuccessStatusCode();
        Assert.Equal(before, (await repo.GitAsync("rev-parse", "HEAD")).Trim());
    }

    [Fact]
    public async Task Status_diff_and_commit_over_http()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var (f, cookie, csrf, id) = await SetupAsync(repo);
        await using var _ = f;
        repo.Write("src/app.txt", "changed\n");

        using var status = await SendAsync(f, cookie, csrf, HttpMethod.Get, $"/api/projects/{id}/git/status");
        var body = await status.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("main", body.GetProperty("branch").GetString());
        Assert.Equal("unstaged", body.GetProperty("files")[0].GetProperty("kind").GetString());

        using var diff = await SendAsync(f, cookie, csrf, HttpMethod.Get, $"/api/projects/{id}/git/diff?mode=base&base=main");
        Assert.Equal(HttpStatusCode.OK, diff.StatusCode);

        using var traversal = await SendAsync(f, cookie, csrf, HttpMethod.Get, $"/api/projects/{id}/git/diff/file?path=..%2Fsecret.txt");
        Assert.Equal(HttpStatusCode.BadRequest, traversal.StatusCode);
        Assert.Equal("invalid_path", (await traversal.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        using var commit = await SendAsync(f, cookie, csrf, HttpMethod.Post, $"/api/projects/{id}/git/commit",
            new { message = "PROJ-1: change", paths = new[] { "src/app.txt" } });
        Assert.Equal(HttpStatusCode.OK, commit.StatusCode);
        Assert.Equal("PROJ-1: change", (await repo.GitAsync("log", "-1", "--format=%s")).Trim());
    }

    [Fact]
    public async Task Sync_refuses_a_remote_that_advanced_after_preview_and_leaves_sibling_edits_alone()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var sibling = Path.Combine(repo.Root, "sibling");
        await repo.GitAsync("worktree", "add", "-q", "-b", "feature", sibling);
        var edited = Path.Combine(sibling, "src", "app.txt");
        File.WriteAllText(edited, "unsaved work\n");
        var (f, cookie, csrf, id) = await SetupAsync(repo);
        await using var _ = f;
        var url = $"/api/projects/{id}/git/checkouts";
        using var list = await SendAsync(f, cookie, csrf, HttpMethod.Get, url);
        list.EnsureSuccessStatusCode();
        var places = await list.Content.ReadFromJsonAsync<JsonElement>();
        var main = places.EnumerateArray().Single(p => p.GetProperty("primary").GetBoolean()).GetProperty("id").GetString();
        var feature = places.EnumerateArray().Single(p => p.GetProperty("branch").GetString() == "feature").GetProperty("id").GetString();
        using var changes = await SendAsync(f, cookie, csrf, HttpMethod.Get, $"{url}/{feature}/changes?mode=current");
        changes.EnsureSuccessStatusCode();
        var diff = await changes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("src/app.txt", diff.GetProperty("files")[0].GetProperty("path").GetString());

        await repo.PushFromOtherCloneAsync("one.txt", "1");
        using var preview = await SendAsync(f, cookie, csrf, HttpMethod.Get, $"{url}/{main}/sync/preview");
        preview.EnsureSuccessStatusCode();
        var plan = await preview.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, plan.GetProperty("incoming").GetInt32());
        var head = await repo.GitAsync("rev-parse", "HEAD");
        await repo.PushFromOtherCloneAsync("two.txt", "2");
        using var sync = await SendAsync(f, cookie, csrf, HttpMethod.Post, $"{url}/{main}/sync",
            new { token = plan.GetProperty("token").GetString() });
        Assert.Equal(HttpStatusCode.Conflict, sync.StatusCode);
        Assert.Equal(head, await repo.GitAsync("rev-parse", "HEAD"));
        Assert.Equal("unsaved work\n", File.ReadAllText(edited));
        Assert.Equal("feature", (await GitTestRepo.RunAsync(sibling, "branch", "--show-current")).Trim());
    }

    [Fact]
    public async Task Checkout_changes_stay_local_and_merge_requires_a_current_preview()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var featurePath = Path.Combine(repo.Root, "feature-folder");
        await repo.GitAsync("worktree", "add", "-q", "-b", "ticket-feature", featurePath);
        var (f, cookie, csrf, id) = await SetupAsync(repo);
        await using var host = f;
        var url = $"/api/projects/{id}/git/checkouts";
        using var list = await SendAsync(f, cookie, csrf, HttpMethod.Get, url);
        var places = await list.Content.ReadFromJsonAsync<JsonElement>();
        var feature = places.EnumerateArray().Single(p => p.GetProperty("branch").GetString() == "ticket-feature").GetProperty("id").GetString();
        var endpoint = $"{url}/{feature}";
        var before = await repo.GitAsync("rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(featurePath, "one.txt"), "first change");
        using var dirty = await SendAsync(f, cookie, csrf, HttpMethod.Post, endpoint + "/remove", new { deleteMergedBranch = false });
        Assert.Equal(HttpStatusCode.Conflict, dirty.StatusCode);
        using var stage = await SendAsync(f, cookie, csrf, HttpMethod.Post, endpoint + "/stage", new { paths = new[] { "one.txt" } });
        stage.EnsureSuccessStatusCode();
        using var commit = await SendAsync(f, cookie, csrf, HttpMethod.Post, endpoint + "/commit",
            new { scope = "staged", message = "First change", push = false });
        commit.EnsureSuccessStatusCode();
        Assert.Equal(before, await repo.GitAsync("rev-parse", "HEAD"));
        Assert.False(File.Exists(Path.Combine(repo.Path, "one.txt")));

        async Task<string> PreviewAsync()
        {
            using var response = await SendAsync(f, cookie, csrf, HttpMethod.Get, endpoint + "/merge/preview");
            response.EnsureSuccessStatusCode();
            var preview = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("main", preview.GetProperty("targetBranch").GetString());
            return preview.GetProperty("token").GetString()!;
        }

        var stale = await PreviewAsync();
        File.WriteAllText(Path.Combine(featurePath, "two.txt"), "second change");
        using var second = await SendAsync(f, cookie, csrf, HttpMethod.Post, endpoint + "/commit",
            new { scope = "all", message = "Second change", push = false });
        second.EnsureSuccessStatusCode();
        using var rejected = await SendAsync(f, cookie, csrf, HttpMethod.Post, endpoint + "/merge",
            new { token = stale, allowMergeCommit = true });
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal(before, await repo.GitAsync("rev-parse", "HEAD"));
        using var merged = await SendAsync(f, cookie, csrf, HttpMethod.Post, endpoint + "/merge",
            new { token = await PreviewAsync(), allowMergeCommit = true });
        merged.EnsureSuccessStatusCode();
        Assert.Equal("second change", File.ReadAllText(Path.Combine(repo.Path, "two.txt")));
        using var removed = await SendAsync(f, cookie, csrf, HttpMethod.Post, endpoint + "/remove", new { deleteMergedBranch = false });
        removed.EnsureSuccessStatusCode();
        Assert.False(Directory.Exists(featurePath));
        Assert.Equal(await repo.GitAsync("rev-parse", "HEAD"), await repo.GitAsync("rev-parse", "ticket-feature"));
    }

    [Fact]
    public async Task Mutations_need_csrf_and_unknown_projects_are_404()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var (f, cookie, csrf, id) = await SetupAsync(repo);
        await using var _ = f;

        using var noCsrf = await SendAsync(f, cookie, "wrong", HttpMethod.Post, $"/api/projects/{id}/git/fetch");
        Assert.Equal(HttpStatusCode.Forbidden, noCsrf.StatusCode);

        using var missing = await SendAsync(f, cookie, csrf, HttpMethod.Get, "/api/projects/NOPE/git/status");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Watcher_pushes_GitChanged_to_project_subscribers()
    {
        using var repo = await GitTestRepo.CreateAsync();
        var (f, cookie, _, id) = await SetupAsync(repo);
        await using var __ = f;

        await using var hub = new HubConnectionBuilder()
            .WithUrl(f.Origin + "/hubs/app", o =>
            {
                o.Headers["Cookie"] = cookie;
                o.Headers["Origin"] = f.Origin;
            })
            .Build();

        var changed = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);

        hub.On<JsonElement[]>("events", batch =>
        {
            foreach (var e in batch)
            {
                if (e.GetProperty("type").GetString() == "GitChanged")
                {
                    changed.TrySetResult(e);
                }
            }
        });

        await hub.StartAsync();
        await hub.InvokeAsync("SubscribeProject", id);

        // The watcher starts once ProjectAdded is dispatched; keep touching a file until an event arrives.
        var deadline = DateTime.UtcNow.AddSeconds(15);

        while (!changed.Task.IsCompleted && DateTime.UtcNow < deadline)
        {
            repo.Write("watched.txt", Guid.NewGuid().ToString());
            try
            {
                await changed.Task.WaitAsync(TimeSpan.FromMilliseconds(700));
            }
            catch (TimeoutException)
            {
                // Not yet: touch the file again.
            }
        }

        var envelope = await changed.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(id, envelope.GetProperty("projectId").GetString());
    }

    [Fact]
    public async Task Stage_nested_repository_returns_400_and_diff_returns_nestedRepository_kind()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var nested = Path.Combine(repo.Path, "extras");
        Directory.CreateDirectory(nested);
        await GitTestRepo.RunAsync(nested, "init", "-q", "-b", "main");
        await GitTestRepo.ConfigureIdentityAsync(nested);
        File.WriteAllText(Path.Combine(nested, "README.md"), "nested\n");
        await GitTestRepo.RunAsync(nested, "add", "README.md");
        await GitTestRepo.RunAsync(nested, "commit", "-q", "-m", "nested init");

        var (f, cookie, csrf, id) = await SetupAsync(repo);
        await using var _ = f;

        using var diff = await SendAsync(f, cookie, csrf, HttpMethod.Get, $"/api/projects/{id}/git/diff/file?mode=current&path=extras%2F");
        Assert.Equal(HttpStatusCode.OK, diff.StatusCode);
        var diffBody = await diff.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("nestedRepository", diffBody.GetProperty("kind").GetString());

        using var stage = await SendAsync(f, cookie, csrf, HttpMethod.Post, $"/api/projects/{id}/git/stage",
            new { paths = new[] { "extras/" } });
        Assert.Equal(HttpStatusCode.BadRequest, stage.StatusCode);
        var stageBody = await stage.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("nested_repository", stageBody.GetProperty("code").GetString());
    }
}
