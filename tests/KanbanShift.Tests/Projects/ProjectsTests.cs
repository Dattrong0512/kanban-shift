using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.Projects.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

public class ProjectsTests
{
    private static async Task<string> InitRepoAsync(TempDir dir, string name = "my-repo")
    {
        var path = Path.Combine(dir.Path, name);
        Directory.CreateDirectory(Path.Combine(path, "src"));
        var r = await CommandProbe.RunAsync("git", ["init", "-q", "-b", "main"], TimeSpan.FromSeconds(20), path);
        Assert.Equal(0, r.ExitCode);
        return path;
    }

    private static async Task<HttpResponseMessage> SendAsync(HostFixture f, HttpMethod method, string path, object? body = null)
    {
        var (cookie, csrf) = await f.LoginAsync();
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
    public async Task Add_from_subfolder_resolves_repo_root_and_rejects_duplicates()
    {
        using var dir = new TempDir();
        var repo = await InitRepoAsync(dir);
        await using var f = await HostFixture.StartAsync();

        using var created = await SendAsync(f, HttpMethod.Post, "/api/projects", new
        {
            path = Path.Combine(repo, "src")
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var project = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("my-repo", project.GetProperty("name").GetString());
        Assert.Equal(repo, project.GetProperty("repoPath").GetString(), ignoreCase: true);

        using var dup = await SendAsync(f, HttpMethod.Post, "/api/projects", new
        {
            path = repo.ToUpperInvariant()
        });
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);

        using var list = await SendAsync(f, HttpMethod.Get, "/api/projects");
        var items = await list.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, items.GetArrayLength());
    }

    [Fact]
    public async Task Non_git_and_missing_folders_are_rejected_with_codes()
    {
        using var dir = new TempDir();
        await using var f = await HostFixture.StartAsync();
        using var notGit = await SendAsync(f, HttpMethod.Post, "/api/projects", new
        {
            path = dir.Path
        });
        Assert.Equal(HttpStatusCode.BadRequest, notGit.StatusCode);
        Assert.Equal("not_git", (await notGit.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        using var missing = await SendAsync(f, HttpMethod.Post, "/api/projects", new
        {
            path = Path.Combine(dir.Path, "nope")
        });
        Assert.Equal("path_missing", (await missing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Remove_is_soft_and_keeps_source_files_then_allows_re_adding()
    {
        using var dir = new TempDir();
        var repo = await InitRepoAsync(dir);
        await using var f = await HostFixture.StartAsync();
        using var created = await SendAsync(f, HttpMethod.Post, "/api/projects", new
        {
            path = repo
        });
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();

        using var del = await SendAsync(f, HttpMethod.Delete, $"/api/projects/{id}");
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
        Assert.True(Directory.Exists(Path.Combine(repo, ".git")));
        Assert.True(Directory.Exists(Path.Combine(repo, "src")));

        using var again = await SendAsync(f, HttpMethod.Post, "/api/projects", new
        {
            path = repo
        });
        Assert.Equal(HttpStatusCode.Created, again.StatusCode);
    }

    [Fact]
    public async Task Onboarding_reports_environment_and_the_cli_folder_until_it_is_added()
    {
        using var dir = new TempDir();
        var repo = await InitRepoAsync(dir);
        await using var f = await HostFixture.StartAsync();
        f.Launch.SuggestProject(Path.Combine(repo, "src"));

        using var res = await SendAsync(f, HttpMethod.Get, "/api/onboarding/checks");
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        var ids = body.GetProperty("checks").EnumerateArray().Select(c => c.GetProperty("id").GetString()).ToList();
        Assert.Equal(OnboardingEnvironmentTests.ExpectedIds, ids);
        Assert.Equal("ok", body.GetProperty("checks")[1].GetProperty("state").GetString(), ignoreCase: true);
        Assert.Equal("ok", body.GetProperty("checks")[0].GetProperty("state").GetString(), ignoreCase: true);
        using var launch = await SendAsync(f, HttpMethod.Get, "/api/launch");
        var suggestion = await launch.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(suggestion.TryGetProperty("checks", out _));
        var pending = suggestion.GetProperty("pendingProject");
        Assert.Equal(repo, pending.GetProperty("repoRoot").GetString(), ignoreCase: true);
        Assert.False(pending.GetProperty("alreadyAdded").GetBoolean());

        using var add = await SendAsync(f, HttpMethod.Post, "/api/projects", new
        {
            path = pending.GetProperty("repoRoot").GetString()
        });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        using var after = await SendAsync(f, HttpMethod.Get, "/api/launch");
        Assert.Equal(JsonValueKind.Null, (await after.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pendingProject").ValueKind);
    }

    [Fact]
    public async Task Project_reads_resolve_linked_worktree_head_without_spawning_git()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        using var dir = new TempDir();
        var worktree = Path.Combine(dir.Path, "linked");
        await repo.GitAsync("worktree", "add", "-b", "feature/linked", worktree);
        await using var f = await HostFixture.StartAsync();
        var projects = f.App.Services.GetRequiredService<IProjectsFacade>();
        var spawns = 0;
        CommandProbe.SpawnObserver.Value = () => Interlocked.Increment(ref spawns);
        try
        {
            var linked = (await projects.AddAsync(worktree)).Project!;
            Assert.True(spawns > 0);
            spawns = 0;
            Assert.Equal("feature/linked", (await projects.GetAsync(linked.Id))?.CurrentBranch);
            Assert.Equal("feature/linked", Assert.Single(await projects.ListAsync()).CurrentBranch);
            Assert.Equal(0, spawns);
            await repo.GitAsync("-C", worktree, "checkout", "--detach");
            spawns = 0;
            Assert.Null((await projects.GetAsync(linked.Id))?.CurrentBranch);
            Assert.Equal(0, spawns);
        }
        finally
        {
            CommandProbe.SpawnObserver.Value = null;
        }
    }

    [Fact]
    public async Task Projects_api_requires_a_session()
    {
        await using var f = await HostFixture.StartAsync();
        using var c = f.Client();
        using var res = await c.GetAsync("/api/projects");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Theory]
    [InlineData(@"C:\Users\me\OneDrive\code\repo", true)]
    [InlineData(@"C:\Users\me\OneDrive - Contoso\repo", true)]
    [InlineData(@"D:\Dropbox\repo", true)]
    [InlineData(@"C:\src\repo", false)]
    public void Synced_folders_are_detected(string path, bool expected) =>
        Assert.Equal(expected, KanbanShift.Modules.Projects.SyncedFoldersProbe.IsSynced(path));

    [Fact]
    public async Task Project_default_base_branch_persists_and_drives_branches_default_base()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.PushFromOtherCloneAsync("dev.txt", "from develop");
        await repo.GitAsync("fetch", "-q", "origin", "main:refs/remotes/origin/develop");
        await using var f = await HostFixture.StartAsync();

        using var created = await SendAsync(f, HttpMethod.Post, "/api/projects", new { path = repo.Path });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        using var bad = await SendAsync(f, HttpMethod.Put, $"/api/projects/{id}/default-base-branch", new { defaultBaseBranch = "--bad" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        using var updated = await SendAsync(f, HttpMethod.Put, $"/api/projects/{id}/default-base-branch", new { defaultBaseBranch = "origin/develop" });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var dto = await updated.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("origin/develop", dto.GetProperty("defaultBaseBranch").GetString());

        using var branchesRes = await SendAsync(f, HttpMethod.Get, $"/api/projects/{id}/git/branches");
        Assert.Equal(HttpStatusCode.OK, branchesRes.StatusCode);
        var branches = await branchesRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("origin/develop", branches.GetProperty("defaultBase").GetString());

        using var cleared = await SendAsync(f, HttpMethod.Put, $"/api/projects/{id}/default-base-branch", new { defaultBaseBranch = "" });
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        var clearedDto = await cleared.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, clearedDto.GetProperty("defaultBaseBranch").ValueKind);
    }
}

public class InstancePipeCommandTests
{
    [Fact]
    public async Task Status_reports_url_without_secrets_and_open_browser_forwards_the_folder()
    {
        await using var f = await HostFixture.StartAsync();
        using var status = await InstancePipeClient.SendAsync(f.Identity, new
        {
            command = "status"
        }, TimeSpan.FromSeconds(5));
        Assert.True(InstancePipeClient.IsOk(status));
        Assert.Equal(f.Origin, status!.RootElement.GetProperty("url").GetString());
        Assert.DoesNotContain("#t=", status.RootElement.GetRawText(), StringComparison.Ordinal);

        var folder = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        Assert.True(await InstancePipeClient.SendOpenBrowserAsync(f.Identity, TimeSpan.FromSeconds(5), folder));
        Assert.Equal(folder, f.Launch.PendingProjectPath);
    }

    [Fact]
    public async Task The_desktop_gets_an_address_that_signs_in_once()
    {
        await using var f = await HostFixture.StartAsync();
        var desktop = Environment.ProcessPath!;
        using var reply = await InstancePipeClient.SendAsync(f.Identity, new
        {
            command = "open-desktop",
            desktopExe = desktop,
        }, TimeSpan.FromSeconds(5));
        Assert.True(InstancePipeClient.IsOk(reply));
        Assert.StartsWith(f.Origin + "/auth#t=", reply!.RootElement.GetProperty("url").GetString(), StringComparison.Ordinal);
        Assert.Equal(Environment.ProcessId, reply.RootElement.GetProperty("pid").GetInt32());
        Assert.Equal(desktop, f.Launch.DesktopExe);
    }

    [Fact]
    public async Task Stop_shuts_the_host_down()
    {
        await using var f = await HostFixture.StartAsync();
        var lifetime = f.App.Lifetime;
        using var reply = await InstancePipeClient.SendAsync(f.Identity, new
        {
            command = "stop"
        }, TimeSpan.FromSeconds(5));
        Assert.True(InstancePipeClient.IsOk(reply));
        var stopped = new TaskCompletionSource();
        lifetime.ApplicationStopping.Register(() => stopped.TrySetResult());
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
