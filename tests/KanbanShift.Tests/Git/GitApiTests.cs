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
        var nested = Path.Combine(repo.Path, "gstack");
        Directory.CreateDirectory(nested);
        await GitTestRepo.RunAsync(nested, "init", "-q", "-b", "main");
        await GitTestRepo.ConfigureIdentityAsync(nested);
        File.WriteAllText(Path.Combine(nested, "README.md"), "nested\n");
        await GitTestRepo.RunAsync(nested, "add", "README.md");
        await GitTestRepo.RunAsync(nested, "commit", "-q", "-m", "nested init");

        var (f, cookie, csrf, id) = await SetupAsync(repo);
        await using var _ = f;

        using var diff = await SendAsync(f, cookie, csrf, HttpMethod.Get, $"/api/projects/{id}/git/diff/file?mode=current&path=gstack%2F");
        Assert.Equal(HttpStatusCode.OK, diff.StatusCode);
        var diffBody = await diff.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("nestedRepository", diffBody.GetProperty("kind").GetString());

        using var stage = await SendAsync(f, cookie, csrf, HttpMethod.Post, $"/api/projects/{id}/git/stage",
            new { paths = new[] { "gstack/" } });
        Assert.Equal(HttpStatusCode.BadRequest, stage.StatusCode);
        var stageBody = await stage.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("nested_repository", stageBody.GetProperty("code").GetString());
    }
}
