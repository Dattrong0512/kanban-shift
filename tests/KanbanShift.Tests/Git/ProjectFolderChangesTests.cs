using System.Text.Json;
using KanbanShift.Modules.Git;

namespace KanbanShift.Tests;

/// <summary>
/// A user saw one modified file in Visual Studio while the app said "No changes · 1 nested repository not included":
/// Local Branch ticket, a nested untracked repository in the project folder, and a tracked file edited outside the app.
/// </summary>
public sealed class ProjectFolderChangesTests
{
    private static async Task AddNestedRepositoryAsync(GitTestRepo repo)
    {
        var nested = Path.Combine(repo.Path, "nested");
        Directory.CreateDirectory(nested);
        await GitTestRepo.RunAsync(nested, "init", "-q", "-b", "main");
        await GitTestRepo.ConfigureIdentityAsync(nested);
        File.WriteAllText(Path.Combine(nested, "a.txt"), "a\n");
        await GitTestRepo.RunAsync(nested, "add", "a.txt");
        await GitTestRepo.RunAsync(nested, "commit", "-q", "-m", "nested");
    }

    private static async Task<JsonElement> StartLocalBranchAsync(SessionsTests.Env env, bool reuse)
    {
        WorkflowTests.Script(env.Claude, new
        {
            match = "Current step: Explain.",
            structured = new { summary = "x", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() },
        });
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/start", new
        {
            workspaceMode = "localBranch",
            reuseExisting = reuse,
            codeProvider = "claudeCode",
        });
        return await WorkflowTests.WaitAsync(env, "explain/idle");
    }

    private static string[] Modified(JsonElement changes) =>
        [.. changes.GetProperty("files").EnumerateArray()
            .Where(f => f.GetProperty("kind").GetString() == "file")
            .Select(f => f.GetProperty("path").GetString()!)];

    [Fact]
    public async Task Repro_A_reused_main()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        await AddNestedRepositoryAsync(env.Repo);
        await StartLocalBranchAsync(env, reuse: true);
        var url = $"/api/tickets/{env.Tickets[0]}/workflow/git/changes";
        Assert.Empty(Modified(await env.Ctx.JsonAsync(HttpMethod.Get, url)));

        env.Repo.Write("src/app.txt", "edited by hand\n");
        Assert.Equal(["src/app.txt"], Modified(await env.Ctx.JsonAsync(HttpMethod.Get, url)));
        Assert.Equal(["src/app.txt"], Modified(await env.Ctx.JsonAsync(HttpMethod.Get, url + "?mode=base")));
        Assert.Equal(["src/app.txt"], Modified(await env.Ctx.JsonAsync(HttpMethod.Get, url + "?paths=src/app.txt")));
    }

    [Fact]
    public async Task Repro_B_own_branch_but_folder_back_on_main()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        await AddNestedRepositoryAsync(env.Repo);
        await StartLocalBranchAsync(env, reuse: false);
        await env.Repo.GitAsync("switch", "-q", "main");
        env.Repo.Write("src/app.txt", "edited by hand\n");
        var url = $"/api/tickets/{env.Tickets[0]}/workflow/git/changes";
        Assert.Equal(["src/app.txt"], Modified(await env.Ctx.JsonAsync(HttpMethod.Get, url)));
    }

    [Fact]
    public async Task Repro_C_other_casing_in_the_watcher_path()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        await StartLocalBranchAsync(env, reuse: true);
        env.Repo.Write("src/app.txt", "edited by hand\n");
        var url = $"/api/tickets/{env.Tickets[0]}/workflow/git/changes";
        Assert.Equal(["src/app.txt"], Modified(await env.Ctx.JsonAsync(HttpMethod.Get, url + "?paths=Src/App.txt")));
    }

    [Fact]
    public async Task Repro_D_one_unusable_path_in_the_batch()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        await StartLocalBranchAsync(env, reuse: true);
        env.Repo.Write("src/app.txt", "edited by hand\n");
        var url = $"/api/tickets/{env.Tickets[0]}/workflow/git/changes";
        Assert.Equal(["src/app.txt"], Modified(await env.Ctx.JsonAsync(HttpMethod.Get, url + "?paths=src/app.txt&paths=-x.tmp")));
    }

    [Fact]
    public void Repro_E_tracked_file_in_a_build_named_folder()
    {
        Assert.False(RepoWatcher.IsIgnoredPath(TestOs.Rooted(@"C:\repo"), TestOs.Rooted(@"C:\repo\tools\bin\run.ps1")));
    }
}
