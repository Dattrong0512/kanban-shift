using KanbanShift.Modules.Git;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Tests;

public class GitDiffTests
{
    [Fact]
    public async Task Live_stats_do_not_count_a_nested_repository_as_a_changed_file()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var nested = Path.Combine(repo.Path, "extras");
        Directory.CreateDirectory(nested);
        await GitTestRepo.RunAsync(nested, "init", "-q", "-b", "main");
        await GitTestRepo.ConfigureIdentityAsync(nested);
        File.WriteAllText(Path.Combine(nested, "README.md"), "nested\n");
        await GitTestRepo.RunAsync(nested, "add", "README.md");
        await GitTestRepo.RunAsync(nested, "commit", "-q", "-m", "nested init");

        var onlyNested = await GitDiffService.ComputeLightweightDiffStatsAsync(repo.Path, TestContext.Current.CancellationToken);
        Assert.Equal(new GitDiffService.LightweightDiffStats(0, 0, 0), onlyNested);

        repo.Write("notes.txt", "one\ntwo\n");
        var withFile = await GitDiffService.ComputeLightweightDiffStatsAsync(repo.Path, TestContext.Current.CancellationToken);
        Assert.Equal(new GitDiffService.LightweightDiffStats(1, 2, 0), withFile);
    }

    [Fact]
    public async Task A_file_that_is_being_read_can_still_be_changed_and_deleted()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        repo.Write("notes.txt", "one\n");
        var path = Path.Combine(repo.Path, "notes.txt");

        await using (WorkingFile.OpenRead(path))
        {
            await File.AppendAllTextAsync(path, "two\n", TestContext.Current.CancellationToken);
            Assert.Equal("one\ntwo\n"u8.ToArray(), await WorkingFile.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
            File.Delete(path);
        }

        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Current_mode_shows_working_changes_renames_and_untracked()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        repo.Write("src/app.txt", "one\nTWO\nthree\nfour\n");
        await repo.GitAsync("mv", "README.md", "README-renamed.md");
        repo.Write("fresh.txt", "a\nb\n");

        var summary = await new GitDiffService().GetSummaryAsync(repo.Path, DiffMode.Current, null);

        var app = Assert.Single(summary.Files, f => f.Path == "src/app.txt");
        Assert.Equal((2, 1), (app.Additions, app.Deletions));
        Assert.Contains(summary.Files, f => f.Path == "README-renamed.md" && f.OldPath == "README.md" && f.Status == 'R');
        Assert.Equal(["fresh.txt"], summary.Untracked);
    }

    [Fact]
    public async Task Base_mode_diffs_against_the_merge_base_with_main()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        await repo.GitAsync("switch", "-q", "-c", "feature");
        repo.Write("feature.txt", "x\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "feature work");

        // main moves on after the branch point; those changes must not show up.
        await repo.GitAsync("switch", "-q", "main");
        repo.Write("main-only.txt", "m");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "main moves");
        await repo.GitAsync("switch", "-q", "feature");
        repo.Write("src/app.txt", "edited\n");

        var diff = new GitDiffService();
        var current = await diff.GetSummaryAsync(repo.Path, DiffMode.Current, null);
        var against = await diff.GetSummaryAsync(repo.Path, DiffMode.Base, "main");

        Assert.Equal(["src/app.txt"], current.Files.Select(f => f.Path));
        Assert.Equal(["feature.txt", "src/app.txt"], against.Files.Select(f => f.Path));
        Assert.Equal("main", against.BaseRef);
        Assert.NotNull(against.MergeBase);
        Assert.Equal('A', against.Files[0].Status);
    }

    [Fact]
    public async Task File_diff_handles_tracked_untracked_binary_large_and_traversal()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        repo.Write("src/app.txt", "one\nTWO\nthree\n");
        repo.Write("notes.txt", "hello\nworld\n");
        File.WriteAllBytes(Path.Combine(repo.Path, "blob.bin"), [1, 0, 2, 0, 3]);
        repo.Write("big.txt", new string('x', (int)GitDiffService.MaxFileBytes + 10));
        var diff = new GitDiffService();

        var tracked = await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "src/app.txt");
        Assert.Contains("-two", tracked.Patch, StringComparison.Ordinal);
        Assert.Contains("+TWO", tracked.Patch, StringComparison.Ordinal);

        var untracked = await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "notes.txt");
        Assert.True(untracked.Untracked);
        Assert.Contains("+world", untracked.Patch, StringComparison.Ordinal);

        Assert.True((await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "blob.bin")).Binary);
        Assert.True((await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "big.txt")).TooLarge);

        var ex = await Assert.ThrowsAsync<GitOperationException>(() => diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "../x"));
        Assert.Equal("invalid_path", ex.Code);
    }

    [Fact]
    public async Task File_diff_is_not_confused_by_a_renamed_path_starting_with_r()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        await repo.GitAsync("mv", "README.md", "READ.md");
        repo.Write("src/app.txt", "one\nTWO\nthree\n");
        var diff = new GitDiffService();

        var edited = await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "src/app.txt");
        Assert.Null(edited.OldPath);
        Assert.Contains("+TWO", edited.Patch, StringComparison.Ordinal);
        Assert.Equal("README.md", (await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "READ.md")).OldPath);
    }

    [Fact]
    public async Task Repository_without_commits_diffs_against_the_empty_tree()
    {
        using var dir = new TempDir();
        await GitTestRepo.RunAsync(dir.Path, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(dir.Path, "a.txt"), "a");
        await GitTestRepo.RunAsync(dir.Path, "add", "a.txt");

        var summary = await new GitDiffService().GetSummaryAsync(dir.Path, DiffMode.Current, null);

        Assert.Equal('A', Assert.Single(summary.Files).Status);
    }

    [Fact]
    public async Task Nested_git_repository_returns_nested_repository_kind_even_with_trailing_slash()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var nested = Path.Combine(repo.Path, "extras");
        Directory.CreateDirectory(nested);
        await GitTestRepo.RunAsync(nested, "init", "-q", "-b", "main");
        await GitTestRepo.ConfigureIdentityAsync(nested);
        File.WriteAllText(Path.Combine(nested, "README.md"), "nested\n");
        await GitTestRepo.RunAsync(nested, "add", "README.md");
        await GitTestRepo.RunAsync(nested, "commit", "-q", "-m", "nested init");

        var diff = new GitDiffService();
        var withSlash = await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "extras/");
        Assert.Equal(FileDiffKind.NestedRepository, withSlash.Kind);
        Assert.Equal("extras", withSlash.Path);
        Assert.True(withSlash.Untracked);
        Assert.Equal("", withSlash.Patch);

        var withoutSlash = await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "extras");
        Assert.Equal(FileDiffKind.NestedRepository, withoutSlash.Kind);
        Assert.Equal("extras", withoutSlash.Path);
    }
}

public class FingerprintTests
{
    [Fact]
    public async Task Submodule_fingerprint_tracks_gitlink_not_uncommitted_nested_files()
    {
        using var repo = await GitTestRepo.CreateAsync(false);
        using var child = await GitTestRepo.CreateAsync(false);
        using var fp = Service();
        await repo.GitAsync("-c", "protocol.file.allow=always", "submodule", "add", "-q", child.Path, "sub");
        await repo.GitAsync("commit", "-qm", "submodule");
        var baseline = (await fp.ComputeAsync(repo.Path)).Tree;
        repo.Write("sub/README.md", "changed");
        Assert.Equal(baseline, (await fp.ComputeAsync(repo.Path)).Tree);

        var sub = Path.Combine(repo.Path, "sub");
        await GitTestRepo.ConfigureIdentityAsync(sub);
        await GitTestRepo.RunAsync(sub, "commit", "-qam", "nested");
        Assert.NotEqual(baseline, (await fp.ComputeAsync(repo.Path)).Tree);
    }

    [Fact]
    public async Task Symlink_retarget_changes_tree_when_Windows_permits_links()
    {
        using var repo = await GitTestRepo.CreateAsync(false);
        using var fp = Service();
        await repo.GitAsync("config", "core.symlinks", "true");
        var link = Path.Combine(repo.Path, "link");
        try
        {
            File.CreateSymbolicLink(link, "README.md");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException && (ex.HResult & 65535) == 1314)
        {
            Assert.Skip("Creating symbolic links requires Developer Mode or the Windows symlink privilege.");
        }

        var baseline = (await fp.ComputeAsync(repo.Path)).Tree;
        File.Delete(link);
        File.CreateSymbolicLink(link, "src/app.txt");
        Assert.NotEqual(baseline, (await fp.ComputeAsync(repo.Path)).Tree);
        File.Delete(link);
    }

    [Fact]
    public async Task Lfs_pointer_tracks_object_id_without_downloading_content()
    {
        using var repo = await GitTestRepo.CreateAsync(false);
        using var fp = Service();
        const string prefix = "version https://git-lfs.github.com/spec/v1\noid sha256:";
        repo.Write("model.ptr", prefix + new string('a', 64) + "\nsize 1024\n");
        var baseline = (await fp.ComputeAsync(repo.Path)).Tree;
        repo.Write("model.ptr", prefix + new string('b', 64) + "\nsize 1024\n");
        Assert.NotEqual(baseline, (await fp.ComputeAsync(repo.Path)).Tree);
    }

    [Fact]
    public async Task Sparse_checkout_keeps_excluded_files_in_tree()
    {
        using var repo = await GitTestRepo.CreateAsync(false);
        using var fp = Service();
        var full = (await fp.ComputeAsync(repo.Path)).Tree;
        await repo.GitAsync("sparse-checkout", "set", "--cone", "other");
        Assert.False(File.Exists(Path.Combine(repo.Path, "src", "app.txt")));
        Assert.Equal(full, (await fp.ComputeAsync(repo.Path)).Tree);
        repo.Write("README.md", "edit");
        Assert.NotEqual(full, (await fp.ComputeAsync(repo.Path)).Tree);
    }

    private static FingerprintService Service() => new(TimeProvider.System);

    [Fact]
    public async Task Clean_tree_equals_head_tree_and_changes_round_trip()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        using var fp = Service();
        var head = (await repo.GitAsync("rev-parse", "HEAD^{tree}")).Trim();

        var clean = await fp.ComputeAsync(repo.Path);
        Assert.Equal(head, clean.Tree);

        repo.Write("src/app.txt", "changed\n");
        var changed = await fp.ComputeAsync(repo.Path);
        Assert.NotEqual(head, changed.Tree);

        repo.Write("src/app.txt", "one\ntwo\nthree\n");
        Assert.Equal(head, (await fp.ComputeAsync(repo.Path)).Tree);
    }

    [Fact]
    public async Task Untracked_counts_ignored_does_not_and_real_index_is_untouched()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        repo.Write(".gitignore", "bin/\n");
        await repo.GitAsync("add", ".gitignore");
        await repo.GitAsync("commit", "-q", "-m", "ignore");
        using var fp = Service();
        var indexPath = Path.Combine(repo.Path, ".git", "index");
        var before = await File.ReadAllBytesAsync(indexPath);
        var baseline = (await fp.ComputeAsync(repo.Path)).Tree;

        repo.Write("bin/output.dll", "ignored");
        Assert.Equal(baseline, (await fp.ComputeAsync(repo.Path)).Tree);

        repo.Write("new.txt", "untracked");
        Assert.NotEqual(baseline, (await fp.ComputeAsync(repo.Path)).Tree);

        Assert.Equal(before, await File.ReadAllBytesAsync(indexPath));
        Assert.Empty(Directory.GetFiles(Path.Combine(repo.Path, ".git"), "ks-fp-*"));
    }

    [Fact]
    public async Task Concurrent_requests_are_coalesced_and_agree()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        repo.Write("x.txt", "x");
        using var fp = Service();

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => fp.ComputeAsync(repo.Path)));

        Assert.Single(results.Select(r => r.Tree).Distinct());
        Assert.True(results.Select(r => r.ComputedAt).Distinct().Count() <= 2, "at most one running + one coalesced run");
    }
}
