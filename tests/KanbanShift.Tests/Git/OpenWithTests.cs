using System.Net;
using System.Text.Json;
using KanbanShift.Modules.Git;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

public sealed class OpenWithTests
{
    private sealed class CapturingOpener : IFileOpener
    {
        public List<(string App, string Folder, string File)> Opened { get; } = [];

        public Task<IReadOnlyList<OpenApp>> AppsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<OpenApp>>([new OpenApp("editor", "Editor")]);

        public Task OpenAsync(string app, string folder, string file, CancellationToken ct)
        {
            Opened.Add((app, folder, file));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Opens_only_files_of_the_checkout()
    {
        var opener = new CapturingOpener();
        await using var env = await SessionsTests.SetupAsync(configure: s => s.AddSingleton<IFileOpener>(opener));
        var url = $"/api/projects/{env.ProjectId}/git/checkouts";
        var id = (await env.Ctx.JsonAsync(HttpMethod.Get, url))[0].GetProperty("id").GetString();
        var apps = await env.Ctx.JsonAsync(HttpMethod.Get, "/api/open-with");
        Assert.Equal("Editor", apps[0].GetProperty("name").GetString());

        Task<JsonElement> OpenAsync(string path, HttpStatusCode expected) => env.Ctx.JsonAsync(HttpMethod.Post, $"{url}/{id}/open", new
        {
            app = "editor",
            path,
        }, expected);
        await OpenAsync("README.md", HttpStatusCode.NoContent);
        await OpenAsync("../outside.txt", HttpStatusCode.BadRequest);
        await OpenAsync("C:/Windows/notepad.exe", HttpStatusCode.BadRequest);
        await OpenAsync("missing.txt", HttpStatusCode.NotFound);

        var (_, folder, file) = Assert.Single(opener.Opened);
        Assert.Equal(Path.Combine(folder, "README.md"), file);
        Assert.Equal(Path.GetFullPath(env.Repo.Path), Path.GetFullPath(folder), ignoreCase: true);
    }

    [Fact]
    public async Task Knows_the_applications_of_this_computer_and_refuses_others()
    {
        var opener = new FileOpener();
        var apps = (await opener.AppsAsync(CancellationToken.None)).Select(a => a.Id).ToList();
        Assert.Contains("notepad", apps);
        Assert.Equal(["choose", "folder"], apps[^2..]);
        var error = await Assert.ThrowsAsync<KanbanShift.Modules.Git.GitOperationException>(() =>
            opener.OpenAsync(@"C:\Windows\System32\calc.exe", Path.GetTempPath(), Path.GetTempFileName(), CancellationToken.None));
        Assert.Equal("unknown_app", error.Code);
    }
}
