using KanbanShift.Infrastructure.Diagnostics;

namespace KanbanShift.Tests;

/// <summary>A throwaway repository (main branch, one commit) with a bare "origin" remote next to it.</summary>
public sealed class GitTestRepo : IDisposable
{
    private readonly TempDir _dir = new();

    private GitTestRepo()
    {
        Path = System.IO.Path.Combine(_dir.Path, "repo");
        RemotePath = System.IO.Path.Combine(_dir.Path, "origin.git");
    }

    public string Path { get; }

    public string RemotePath { get; }

    public string Root => _dir.Path;

    public static async Task<GitTestRepo> CreateAsync(bool withRemote = true)
    {
        var repo = new GitTestRepo();
        Directory.CreateDirectory(repo.Path);
        await repo.GitAsync("init", "-q", "-b", "main");
        await ConfigureIdentityAsync(repo.Path);
        repo.Write("README.md", "# test\n");
        repo.Write("src/app.txt", "one\ntwo\nthree\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "initial");

        if (withRemote)
        {
            await RunAsync(repo._dir.Path, "init", "-q", "--bare", "-b", "main", repo.RemotePath);
            await repo.GitAsync("remote", "add", "origin", repo.RemotePath);
            await repo.GitAsync("push", "-q", "-u", "origin", "main");
        }

        return repo;
    }

    public void Write(string relative, string content)
    {
        var full = System.IO.Path.Combine(Path, relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    public Task<string> GitAsync(params string[] args) => RunAsync(Path, args);

    /// <summary>Clones origin elsewhere, commits there and pushes — so our repo falls behind.</summary>
    public async Task PushFromOtherCloneAsync(string file, string content)
    {
        var other = System.IO.Path.Combine(_dir.Path, "other-" + Guid.NewGuid().ToString("N")[..6]);
        await RunAsync(_dir.Path, "clone", "-q", RemotePath, other);
        await ConfigureIdentityAsync(other);
        File.WriteAllText(System.IO.Path.Combine(other, file), content);
        await RunAsync(other, "add", "-A");
        await RunAsync(other, "commit", "-q", "-m", "from other clone");
        await RunAsync(other, "push", "-q");
    }

    public static async Task ConfigureIdentityAsync(string path)
    {
        await RunAsync(path, "config", "user.name", "Test User");
        await RunAsync(path, "config", "user.email", "test@example.invalid");
        await RunAsync(path, "config", "commit.gpgsign", "false");
        await RunAsync(path, "config", "core.autocrlf", "false");
    }

    public static async Task<string> RunAsync(string cwd, params string[] args)
    {
        var r = await CommandProbe.RunAsync("git", args, TimeSpan.FromSeconds(60), cwd);

        if (r.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {r.Output}");
        }

        return r.Output ?? "";
    }

    public void Dispose()
    {
        // Git marks object files read-only; clear that so the temp folder can be deleted.
        if (Directory.Exists(_dir.Path))
        {
            foreach (var file in Directory.EnumerateFiles(_dir.Path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // A lock file of a Git command that ended just now.
                }
            }
        }

        _dir.Dispose();
    }
}
