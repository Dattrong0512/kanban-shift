using System.Diagnostics;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Git;
using KanbanShift.Modules.Git.Contracts;
using Xunit;

namespace KanbanShift.Tests.Git;

public sealed class CheckpointsTests
{
    [Fact]
    public async Task SaveAndRestorePreserveTheBranchAndIndex()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var repo = new TestRepository();
        await repo.InitializeAsync(ct);

        repo.Write("staged.txt", "staged in the index\n");
        await repo.GitAsync(["add", "--", "staged.txt"], ct);
        repo.Write("staged.txt", "staged with further edits\n");
        repo.Write("unstaged.txt", "unstaged changes\n");
        repo.Write("untracked.txt", "untracked contents\n");
        repo.Delete("deleted.txt");
        repo.Write("cache.ignored", "first ignored contents\n");

        var head = await repo.GitAsync(["rev-parse", "HEAD"], ct);
        var branch = await repo.GitAsync(["symbolic-ref", "HEAD"], ct);
        var status = await repo.GitAsync(["status", "--porcelain=v2", "--branch"], ct);
        var index = repo.IndexBytes();

        var saved = await repo.Service.SaveAsync(
            TestRepository.TicketId, repo.Workspace, CheckpointReason.Manual, "Before edits", ct);

        Assert.Equal(4, saved.Files);
        Assert.Equal(3L, saved.Additions);
        Assert.Equal(3L, saved.Deletions);
        Assert.Equal("Before edits", saved.Label);
        Assert.Equal(status, await repo.GitAsync(["status", "--porcelain=v2", "--branch"], ct));
        Assert.Equal(index, repo.IndexBytes());
        Assert.Equal(head, await repo.GitAsync(["rev-parse", $"{repo.RefName(saved.Id)}^"], ct));

        repo.Write("staged.txt", "different staged working contents\n");
        repo.Write("unstaged.txt", "different unstaged contents\n");
        repo.Delete("untracked.txt");
        repo.Write("deleted.txt", "recreated\n");
        repo.Delete("kept.txt");
        repo.Write("extra/nested/a.txt", "remove with its folders\n");
        repo.Write("scratch/a.txt", "remove while keeping its folder\n");
        repo.Write("scratch/cache.ignored", "keep this file\n");
        repo.Write("cache.ignored", "keep the latest ignored contents\n");

        var beforeRestore = await repo.Service.RestoreAsync(TestRepository.TicketId, saved.Id, ct);

        Assert.Equal(CheckpointReason.Restore, beforeRestore.Reason);
        Assert.Equal("staged with further edits\n", repo.Read("staged.txt"));
        Assert.Equal("unstaged changes\n", repo.Read("unstaged.txt"));
        Assert.Equal("untracked contents\n", repo.Read("untracked.txt"));
        Assert.Equal("original kept\n", repo.Read("kept.txt"));
        Assert.False(File.Exists(repo.PathFor("deleted.txt")));
        Assert.False(Directory.Exists(repo.PathFor("extra")));
        Assert.False(File.Exists(repo.PathFor("scratch/a.txt")));
        Assert.Equal("keep this file\n", repo.Read("scratch/cache.ignored"));
        Assert.Equal("keep the latest ignored contents\n", repo.Read("cache.ignored"));

        var checkpoints = await repo.Service.ListAsync(TestRepository.TicketId, ct);
        Assert.Equal(new[] { beforeRestore, saved }, checkpoints);

        await repo.Service.RestoreAsync(TestRepository.TicketId, beforeRestore.Id, ct);

        Assert.Equal("different staged working contents\n", repo.Read("staged.txt"));
        Assert.Equal("different unstaged contents\n", repo.Read("unstaged.txt"));
        Assert.Equal("recreated\n", repo.Read("deleted.txt"));
        Assert.Equal("remove with its folders\n", repo.Read("extra/nested/a.txt"));
        Assert.Equal("remove while keeping its folder\n", repo.Read("scratch/a.txt"));
        Assert.Equal("keep this file\n", repo.Read("scratch/cache.ignored"));
        Assert.Equal("keep the latest ignored contents\n", repo.Read("cache.ignored"));
        Assert.False(File.Exists(repo.PathFor("untracked.txt")));
        Assert.False(File.Exists(repo.PathFor("kept.txt")));
        Assert.Equal(head, await repo.GitAsync(["rev-parse", "HEAD"], ct));
        Assert.Equal(branch, await repo.GitAsync(["symbolic-ref", "HEAD"], ct));
        Assert.Equal(index, repo.IndexBytes());
    }

    [Fact]
    public async Task SaveReturnsThePreviousCheckpointWhenTheTreeIsUnchanged()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var repo = new TestRepository();
        await repo.InitializeAsync(ct);

        var first = await repo.Service.SaveAsync(
            TestRepository.TicketId, repo.Workspace, CheckpointReason.Turn, "First", ct);
        repo.Write("cache.ignored", "ignored change\n");

        var second = await repo.Service.SaveAsync(
            TestRepository.TicketId, repo.Workspace, CheckpointReason.Takeover, "Second", ct);

        Assert.Equal(first, second);
        Assert.Equal(first, Assert.Single(await repo.Service.ListAsync(TestRepository.TicketId, ct)));
        Assert.Equal(repo.RefName(first.Id), await repo.GitAsync(
            ["for-each-ref", "--format=%(refname)", TestRepository.RefPrefix], ct));
    }

    [Fact]
    public async Task SavePrunesOldCheckpointsAndDeleteRemovesRemainingRefs()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var repo = new TestRepository();
        await repo.InitializeAsync(ct);

        var saved = new List<CheckpointDto>();
        for (var number = 0; number < 51; number++)
        {
            repo.Write("changing.txt", FormattableString.Invariant($"{number}\n"));
            saved.Add(await repo.Service.SaveAsync(
                TestRepository.TicketId, repo.Workspace, CheckpointReason.Turn, null, ct));
        }

        var listed = await repo.Service.ListAsync(TestRepository.TicketId, ct);
        Assert.Equal(saved.Skip(1).Reverse().ToArray(), listed.ToArray());

        var refs = await repo.GitAsync(
            ["for-each-ref", "--format=%(refname)", TestRepository.RefPrefix], ct);
        Assert.Equal(50, refs.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.DoesNotContain(repo.RefName(saved[0].Id), refs, StringComparison.Ordinal);

        var beforeRestore = await repo.Service.RestoreAsync(TestRepository.TicketId, saved[1].Id, ct);
        Assert.Equal("1\n", repo.Read("changing.txt"));
        listed = await repo.Service.ListAsync(TestRepository.TicketId, ct);
        Assert.Equal(50, listed.Count);
        Assert.Equal(beforeRestore, listed[0]);

        await repo.Service.DeleteForTicketAsync(TestRepository.TicketId, ct);

        Assert.Empty(await repo.Service.ListAsync(TestRepository.TicketId, ct));
        Assert.Empty(await repo.GitAsync(
            ["for-each-ref", "--format=%(refname)", TestRepository.RefPrefix], ct));
    }

    [Fact]
    public async Task SaveRejectsAnOversizedUntrackedFile()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var repo = new TestRepository();
        await repo.InitializeAsync(ct);

        using (var file = File.Create(repo.PathFor("large.bin")))
        {
            file.SetLength(FingerprintService.LargeUntrackedBytes + 1);
        }

        var error = await Assert.ThrowsAsync<GitOperationException>(() => repo.Service.SaveAsync(
            TestRepository.TicketId, repo.Workspace, CheckpointReason.Turn, null, ct));

        Assert.Equal("too_large", error.Code);
        Assert.Contains("large.bin", error.Message, StringComparison.Ordinal);
        Assert.Empty(await repo.Service.ListAsync(TestRepository.TicketId, ct));
    }

    [Fact]
    public async Task RestoreRefusesAnInProgressMergeBeforeSaving()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var repo = new TestRepository();
        await repo.InitializeAsync(ct);

        var checkpoint = await repo.Service.SaveAsync(
            TestRepository.TicketId, repo.Workspace, CheckpointReason.Manual, null, ct);

        await repo.GitAsync(["switch", "-c", "other"], ct);
        repo.Write("merged.txt", "incoming contents\n");
        await repo.CommitAsync(ct);
        await repo.GitAsync(["switch", "main"], ct);
        await repo.GitAsync(["merge", "--no-ff", "--no-commit", "other"], ct);

        var status = await repo.GitAsync(["status", "--porcelain=v2", "--branch"], ct);
        var error = await Assert.ThrowsAsync<GitOperationException>(() =>
            repo.Service.RestoreAsync(TestRepository.TicketId, checkpoint.Id, ct));

        Assert.Equal("restore_blocked", error.Code);
        Assert.Contains("MERGE_HEAD", error.Message, StringComparison.Ordinal);
        Assert.Equal(status, await repo.GitAsync(["status", "--porcelain=v2", "--branch"], ct));
        Assert.Equal(checkpoint, Assert.Single(await repo.Service.ListAsync(TestRepository.TicketId, ct)));
    }

    private sealed class TestRepository : IAsyncDisposable
    {
        public const string TicketId = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
        public const string RefPrefix = "refs/kanbanshift/checkpoints/" + TicketId + "/";

        private readonly string _root = Path.Combine(Path.GetTempPath(), $"ks-checkpoints-{Guid.NewGuid():N}");
        private readonly FingerprintService _fingerprints = new(TimeProvider.System);
        private readonly SqliteDatabase _database;

        public TestRepository()
        {
            Workspace = Path.Combine(_root, "workspace");
            Directory.CreateDirectory(Workspace);
            _database = new SqliteDatabase(Path.Combine(_root, "test.db"));
            Service = new Checkpoints(_database, _fingerprints, TimeProvider.System);
        }

        public string Workspace { get; }

        public Checkpoints Service { get; }

        public async Task InitializeAsync(CancellationToken ct)
        {
            var assembly = typeof(Checkpoints).Assembly;
            var resource = assembly.GetManifestResourceNames()
                .Single(name => name.EndsWith("0068_checkpoints.sql", StringComparison.Ordinal));

            using var stream = assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidOperationException("The checkpoint migration is missing.");
            using var reader = new StreamReader(stream);
            var migration = await reader.ReadToEndAsync(ct);

            await _database.WriteAsync(async (connection, transaction) =>
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    CREATE TABLE tickets (id TEXT PRIMARY KEY);
                    INSERT INTO tickets (id) VALUES ($id);
                    """ + "\n" + migration;
                command.Parameters.AddWithValue("$id", TicketId);
                await command.ExecuteNonQueryAsync(ct);
            }, ct);

            await GitAsync(["init", "--initial-branch=main"], ct);
            await GitAsync(["config", "core.autocrlf", "false"], ct);
            Write(".gitignore", "*.ignored\n");
            Write("staged.txt", "original staged\n");
            Write("unstaged.txt", "original unstaged\n");
            Write("deleted.txt", "original deleted\n");
            Write("kept.txt", "original kept\n");
            await CommitAsync(ct);
        }

        public string PathFor(string path) => Path.Combine(Workspace, path);

        public string RefName(string id) => RefPrefix + id;

        public byte[] IndexBytes() => File.ReadAllBytes(PathFor(".git/index"));

        public string Read(string path) => File.ReadAllText(PathFor(path));

        public void Delete(string path) => File.Delete(PathFor(path));

        public void Write(string path, string contents)
        {
            var fullPath = PathFor(path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, contents);
        }

        public async Task CommitAsync(CancellationToken ct)
        {
            await GitAsync(["add", "--all"], ct);
            await GitAsync(["commit", "-m", "Test commit"], ct);
        }

        public async Task<string> GitAsync(string[] args, CancellationToken ct)
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = Workspace,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
            start.Environment["LC_ALL"] = "C";

            string[] arguments =
            [
                "--no-optional-locks",
                "-c", "user.name=Checkpoint Tests",
                "-c", "user.email=checkpoints@example.test",
                "-c", "commit.gpgSign=false",
                "-c", "core.hooksPath=/dev/null",
                "-c", "core.autocrlf=false",
                .. args,
            ];

            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start) ?? throw new InvalidOperationException("Git could not start.");
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var error = process.StandardError.ReadToEndAsync(ct);

            await process.WaitForExitAsync(ct);
            var stderr = await error;
            Assert.True(process.ExitCode == 0, stderr);
            return (await output).TrimEnd('\r', '\n');
        }

        public async ValueTask DisposeAsync()
        {
            _fingerprints.Dispose();
            await _database.DisposeAsync();

            // Git marks its object files read-only.
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
    }
}
