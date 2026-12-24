using KanbanShift.Modules.Git;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Tests;

/// <summary>D35: which files are tests, and the exact change set between a base commit and a workspace fingerprint (real Git).</summary>
public sealed class TestChangesTests
{
    private const string Original = "Assert.Equal(401, response.Status);\n// line two\n// line three\n// line four\n";

    [Theory]
    [InlineData("tests/login.cs", true)]
    [InlineData("src/__tests__/login.ts", true)]
    [InlineData("src/login.test.tsx", true)]
    [InlineData("src/login.spec.ts", true)]
    [InlineData("e2e/login.ts", true)]
    [InlineData("Shop.Tests/Login.cs", true)]
    [InlineData("UnitTests/Login.cs", true)]
    [InlineData("src/LoginTests.cs", true)]
    [InlineData("src/test/java/LoginIT.java", true)]
    [InlineData("pkg/login_test.go", true)]
    [InlineData("app/test_login.py", true)]
    [InlineData("spec/login_spec.rb", true)]
    [InlineData("playwright.config.ts", true)]
    [InlineData("frontend/vitest.config.mts", true)]
    [InlineData("jest.config.js", true)]
    [InlineData("ci.runsettings", true)]
    [InlineData("conftest.py", true)]
    [InlineData("src/Latest.cs", false)]
    [InlineData("src/Contest.java", false)]
    [InlineData("src/latest/app.ts", false)]
    [InlineData("src/login.ts", false)]
    [InlineData("tests/README.md", false)]
    [InlineData("tests/packages.lock.json", false)]
    [InlineData("package.json", false)]
    public void Test_files_are_recognised_by_path(string path, bool expected) => Assert.Equal(expected, TestFiles.IsTest(path));

    [Theory]
    [InlineData("package.json", """{"scripts":{"test":"vitest run","build":"vite"}}""", """{"scripts":{"test":"exit 0","build":"vite"}}""", true)]
    [InlineData("package.json", """{"scripts":{"test":"vitest run"}}""", """{"scripts":{}}""", true)]
    [InlineData("package.json", """{"scripts":{"test":"vitest run"}}""", """{"scripts":{"test":"vitest run","test:e2e":"playwright test"},"dependencies":{"a":"1"}}""", false)]
    [InlineData("package.json", """{"jest":{"a":1}}""", """{"jest":{"a":2}}""", true)]
    [InlineData("package.json", """{"scripts":{"test":"x"}}""", "not json", true)]
    [InlineData("pyproject.toml", "[project]\nversion='1'\n[tool.pytest.ini_options]\naddopts='-q'\n", "[project]\nversion='2'\n[tool.pytest.ini_options]\naddopts='-q'\n", false)]
    [InlineData("pyproject.toml", "[tool.pytest.ini_options]\naddopts='-q'\n", "[tool.pytest.ini_options]\naddopts='-q --ignore=tests/login'\n", true)]
    [InlineData("vite.config.ts", "export default { plugins: [] }", "export default { plugins: [a] }", false)]
    [InlineData("vite.config.ts", "export default { test: {} }", "export default { test: { exclude: ['a'] } }", true)]
    public void Only_a_change_of_the_test_settings_counts_in_shared_files(string path, string before, string after, bool expected)
    {
        Assert.True(TestFiles.MayHoldTestSettings(path));
        Assert.Equal(expected, TestFiles.TestSettingsChanged(path, before, after));
    }

    private static async Task<(GitTestRepo Repo, string Base)> TicketAsync()
    {
        var repo = await GitTestRepo.CreateAsync();
        repo.Write("tests/login.cs", Original);
        repo.Write("tests/old.cs", "old test\nthat stays\nmostly the same\n");
        repo.Write("tests/gone.cs", "a test nobody likes\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "tests");
        var sha = (await repo.GitAsync("rev-parse", "HEAD")).Trim();
        await repo.GitAsync("switch", "-q", "-c", "ticket");
        return (repo, sha);
    }

    private static async Task<TestChangeSet> ChangesAsync(GitTestRepo repo, string baseSha, string? baseBranch = "main", bool patches = false)
    {
        using var fingerprints = new FingerprintService(TimeProvider.System);
        var tree = (await fingerprints.ComputeAsync(repo.Path)).Tree;
        var changes = await TestChangeService.GetAsync(repo.Path, new TestChangesRequest(baseSha, baseBranch, tree), default);
        return patches ? await TestChangeService.WithPatchesAsync(repo.Path, changes, tree, 60_000, default) : changes;
    }

    [Fact]
    public async Task Changed_renamed_and_deleted_tests_are_found_without_a_commit_and_new_tests_pass()
    {
        var (repo, start) = await TicketAsync();
        using var _ = repo;
        repo.Write("src/app.txt", "code\n");
        repo.Write("tests/new.cs", "a new test\n");
        var clean = await ChangesAsync(repo, start);
        Assert.Empty(clean.Files);
        Assert.Equal("", clean.Hash);

        repo.Write("tests/login.cs", Original.Replace("401", "200", StringComparison.Ordinal));
        File.Move(Path.Combine(repo.Path, "tests/old.cs"), Path.Combine(repo.Path, "tests/renamed.cs"));
        File.Delete(Path.Combine(repo.Path, "tests/gone.cs"));
        var changed = await ChangesAsync(repo, start, patches: true);
        Assert.Equal([("tests/gone.cs", "deleted"), ("tests/login.cs", "modified"), ("tests/renamed.cs", "renamed")], changed.Files.Select(f => (f.Path, f.Status)));
        Assert.Equal("tests/old.cs", changed.Files[2].OldPath);
        Assert.Contains("-Assert.Equal(401", changed.Files[1].Patch, StringComparison.Ordinal);
        Assert.Contains("+Assert.Equal(200", changed.Files[1].Patch, StringComparison.Ordinal);

        // The hash stands for exactly this set: other code does not matter, another edit of a test does.
        repo.Write("src/app.txt", "more code\n");
        Assert.Equal(changed.Hash, (await ChangesAsync(repo, start)).Hash);
        repo.Write("tests/login.cs", Original.Replace("401", "201", StringComparison.Ordinal));
        Assert.NotEqual(changed.Hash, (await ChangesAsync(repo, start)).Hash);

        // Committing the change does not hide it.
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "ticket work");
        Assert.Equal(3, (await ChangesAsync(repo, start)).Files.Count);
    }

    [Theory]
    [InlineData("merge")]
    [InlineData("rebase")]
    public async Task Syncing_from_the_base_branch_does_not_count_as_a_test_change(string strategy)
    {
        var (repo, start) = await TicketAsync();
        using var _ = repo;
        repo.Write("src/ticket.txt", "work\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "ticket work");
        await repo.GitAsync("switch", "-q", "main");
        repo.Write("tests/login.cs", "changed by a colleague\n");
        await repo.GitAsync("commit", "-q", "-am", "colleague");
        await repo.GitAsync("switch", "-q", "ticket");

        // The base moved, the ticket did not take it over yet.
        Assert.Empty((await ChangesAsync(repo, start)).Files);
        await repo.GitAsync(strategy == "merge" ? ["merge", "-q", "--no-edit", "main"] : ["rebase", "-q", "main"]);
        Assert.Empty((await ChangesAsync(repo, start)).Files);

        // Without the sync commit known, the colleague's edit would look like the agent's.
        Assert.Single((await ChangesAsync(repo, start, baseBranch: null)).Files);

        // The ticket's own edit is still found after the sync.
        repo.Write("tests/old.cs", "weakened\n");
        Assert.Equal("tests/old.cs", Assert.Single((await ChangesAsync(repo, start)).Files).Path);
    }

    [Fact]
    public async Task A_sync_from_the_remote_branch_and_a_base_ahead_of_the_ticket_are_understood()
    {
        var (repo, start) = await TicketAsync();
        using var _ = repo;
        await repo.GitAsync("push", "-q", "origin", "main");
        await repo.PushFromOtherCloneAsync("tests/login.cs", "changed by a colleague\n");
        await repo.GitAsync("fetch", "-q");
        var remote = (await repo.GitAsync("rev-parse", "origin/main")).Trim();

        // A reused workspace records the tip of the base branch, which its own branch may not contain yet.
        Assert.Empty((await ChangesAsync(repo, remote)).Files);
        await repo.GitAsync("merge", "-q", "--no-edit", "origin/main");
        Assert.Empty((await ChangesAsync(repo, start)).Files);
    }

    [Fact]
    public async Task A_base_that_is_not_in_the_repository_is_an_error_not_an_empty_set()
    {
        var (repo, _) = await TicketAsync();
        using var owned = repo;
        await Assert.ThrowsAsync<GitOperationException>(() => ChangesAsync(repo, new string('a', 40)));
    }
}
