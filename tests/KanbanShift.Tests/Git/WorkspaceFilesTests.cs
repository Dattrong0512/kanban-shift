using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.Git;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

public sealed class WorkspaceFilesTests
{
    [Fact]
    public async Task Lists_folders_and_ignored_files_and_ranks_existing_search_results()
    {
        var ct = TestContext.Current.CancellationToken;
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        await using var host = await HostFixture.StartAsync();
        var files = new WorkspaceFiles(host.App.Services.GetRequiredService<GitService>());

        repo.Write(".gitignore", "ignored.txt\n");
        repo.Write("ignored.txt", "ignored");
        repo.Write("app-notes.txt", "one");
        repo.Write("notes/app/deep.txt", "two");
        File.Delete(Path.Combine(repo.Path, "src", "app.txt"));

        var list = await files.ListAsync(repo.Path, "", ct);
        Assert.Equal(new[] { "notes", "src" }, list.Entries.Take(2).Select(entry => entry.Name));
        Assert.All(list.Entries.Take(2), entry => Assert.Equal("folder", entry.Kind));
        Assert.DoesNotContain(list.Entries, entry => entry.Name == ".git");
        Assert.True(Assert.Single(list.Entries, entry => entry.Name == "ignored.txt").Ignored);

        var first = await files.FindAsync(repo.Path, "APP notes", 1, ct);
        Assert.Equal(new[] { "app-notes.txt" }, first.Paths);
        Assert.True(first.Truncated);

        var all = await files.FindAsync(repo.Path, "app", null, ct);
        Assert.Equal(new[] { "app-notes.txt", "notes/app/deep.txt" }, all.Paths);
        Assert.False(all.Truncated);
    }

    [Fact]
    public async Task Saves_against_raw_hash_and_preserves_the_bom_and_line_endings()
    {
        var ct = TestContext.Current.CancellationToken;
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        await using var host = await HostFixture.StartAsync();
        var files = new WorkspaceFiles(host.App.Services.GetRequiredService<GitService>());
        var path = Path.Combine(repo.Path, "src", "app.txt");
        var encoding = new UTF8Encoding(true);
        byte[] original = [.. encoding.GetPreamble(), .. encoding.GetBytes("one\r\ntwo\r\nthree\n")];
        await File.WriteAllBytesAsync(path, original, ct);

        var read = await files.ReadAsync(repo.Path, "src/app.txt", ct);
        Assert.Equal("one\ntwo\nthree\n", read.Content);
        Assert.Equal("mixed", read.Eol);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(original)), read.Hash);

        var saved = await files.SaveAsync(repo.Path, "src/app.txt", "one\nedited\nthree\n", read.Hash, ct);
        byte[] expected = [.. encoding.GetPreamble(), .. encoding.GetBytes("one\r\nedited\r\nthree\n")];
        Assert.Equal(expected, await File.ReadAllBytesAsync(path, ct));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(expected)), saved.Hash);

        var stale = await Assert.ThrowsAsync<WorkspaceFileChangedException>(() =>
            files.SaveAsync(repo.Path, "src/app.txt", "stale\n", read.Hash, ct));
        Assert.Equal(saved.Hash, stale.CurrentHash);
        Assert.Equal(expected, await File.ReadAllBytesAsync(path, ct));

        File.Delete(path);
        var gone = await Assert.ThrowsAsync<WorkspaceFileChangedException>(() =>
            files.SaveAsync(repo.Path, "src/app.txt", "stale\n", saved.Hash, ct));
        Assert.Null(gone.CurrentHash);
    }

    [Fact]
    public async Task Identifies_binary_and_large_files_and_hashes_open_paths()
    {
        var ct = TestContext.Current.CancellationToken;
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        await using var host = await HostFixture.StartAsync();
        var files = new WorkspaceFiles(host.App.Services.GetRequiredService<GitService>());

        await File.WriteAllBytesAsync(Path.Combine(repo.Path, "nul.bin"), new byte[] { 65, 0, 66 }, ct);
        await File.WriteAllBytesAsync(Path.Combine(repo.Path, "invalid.txt"), new byte[] { 0xc3, 0x28 }, ct);
        await File.WriteAllBytesAsync(Path.Combine(repo.Path, "large.txt"), new byte[2 * 1024 * 1024 + 1], ct);

        var nul = await files.ReadAsync(repo.Path, "nul.bin", ct);
        var invalid = await files.ReadAsync(repo.Path, "invalid.txt", ct);
        var large = await files.ReadAsync(repo.Path, "large.txt", ct);
        Assert.True(nul.Binary);
        Assert.True(invalid.Binary);
        Assert.True(large.TooLarge);
        Assert.Null(nul.Content);
        Assert.Null(invalid.Content);
        Assert.Null(large.Content);

        var hashes = await files.HashesAsync(repo.Path, ["nul.bin", "large.txt", "absent.txt"], ct);
        Assert.Equal(nul.Hash, hashes.Hashes["nul.bin"]);
        Assert.Equal(large.Hash, hashes.Hashes["large.txt"]);
        Assert.Null(hashes.Hashes["absent.txt"]);
    }

    [Fact]
    public async Task Checks_write_paths_and_recycles_full_paths()
    {
        var ct = TestContext.Current.CancellationToken;
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        await using var host = await HostFixture.StartAsync();
        var git = host.App.Services.GetRequiredService<GitService>();
        var files = new WorkspaceFiles(git);
        var recycled = new List<string>();

        git.Recycle = paths =>
        {
            foreach (var path in paths)
            {
                recycled.Add(path);

                if (Path.GetFileName(path) == "Report.txt")
                {
                    File.Delete(path);
                }
            }

            return Task.FromResult<IReadOnlyList<string>>([.. paths.Where(Path.Exists)]);
        };

        await files.CreateAsync(repo.Path, "docs/report.txt", false, ct);
        var duplicate = await Assert.ThrowsAsync<GitOperationException>(() => files.CreateAsync(repo.Path, "docs/report.txt", false, ct));
        Assert.Equal("exists", duplicate.Code);

        await files.RenameAsync(repo.Path, "docs/report.txt", "docs/Report.txt", ct);
        Assert.Equal("Report.txt", Assert.Single(Directory.EnumerateFiles(Path.Combine(repo.Path, "docs")).Select(Path.GetFileName)));

        await files.CreateAsync(repo.Path, "docs/keep", true, ct);
        var failure = await Assert.ThrowsAsync<GitOperationException>(() => files.DeleteAsync(repo.Path, ["docs/Report.txt", "docs/keep"], ct));
        Assert.Equal("delete_failed", failure.Code);
        Assert.Equal(new[] { Path.Combine(repo.Path, "docs", "Report.txt"), Path.Combine(repo.Path, "docs", "keep") }, recycled);
        Assert.False(File.Exists(Path.Combine(repo.Path, "docs", "Report.txt")));

        var metadata = await Assert.ThrowsAsync<GitOperationException>(() => files.CreateAsync(repo.Path, "docs/.GiT. /config", false, ct));
        Assert.Equal("invalid_path", metadata.Code);

        var nested = Path.Combine(repo.Path, "nested");
        Directory.CreateDirectory(nested);
        await GitTestRepo.RunAsync(nested, "init", "-q");
        var repository = await Assert.ThrowsAsync<GitOperationException>(() => files.CreateAsync(repo.Path, "nested/new.txt", false, ct));
        Assert.Equal("nested_repository", repository.Code);
    }

    [Fact]
    public async Task Save_returns_the_current_hash_when_the_file_changes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        await using var host = await HostFixture.StartAsync();
        var (cookie, csrf) = await host.LoginAsync();
        using var client = host.Client();
        client.DefaultRequestHeaders.Add("Cookie", cookie);
        client.DefaultRequestHeaders.Add("Origin", host.Origin);
        client.DefaultRequestHeaders.Add(LocalSecurityMiddleware.CsrfHeader, csrf);

        using var project = await client.PostAsJsonAsync("/api/projects", new { path = repo.Path }, ct);
        project.EnsureSuccessStatusCode();
        var id = (await project.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString();

        var checkoutUrl = $"/api/projects/{id}/git/checkouts";
        var checkouts = await client.GetFromJsonAsync<JsonElement>(checkoutUrl, ct);
        var checkout = checkouts[0].GetProperty("id").GetString();
        var url = $"{checkoutUrl}/{checkout}/files";
        var read = await client.GetFromJsonAsync<JsonElement>($"{url}/content?path=src%2Fapp.txt", ct);
        var expectedHash = read.GetProperty("hash").GetString();

        repo.Write("src/app.txt", "external edit\n");

        using var result = await client.PostAsJsonAsync($"{url}/save",
            new { path = "src/app.txt", content = "my edit\n", expectedHash }, ct);
        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        var error = await result.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("file_changed", error.GetProperty("code").GetString());
        var bytes = await File.ReadAllBytesAsync(Path.Combine(repo.Path, "src", "app.txt"), ct);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), error.GetProperty("currentHash").GetString());
        Assert.Equal("external edit\n", Encoding.UTF8.GetString(bytes));
    }
}
