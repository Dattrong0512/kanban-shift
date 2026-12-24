using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.Evidence;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

/// <summary>Settings → Storage → Evidence (D34): counts and deletes files of test runs, never results, never anything outside its folder.</summary>
public sealed class EvidenceTests
{
    private static SqliteDatabase Db(SessionsTests.Env env) => env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();

    private static string Root(SessionsTests.Env env) => env.Ctx.F.App.Services.GetRequiredService<IEvidenceStore>().Root;

    /// <summary>A finished test run with the given files; each file gets a row unless <paramref name="rows"/> is false.</summary>
    private static async Task<string> AddRunAsync(SessionsTests.Env env, int number, string status, int ticket = 0, bool rows = true,
        params (string Path, int Size)[] files)
    {
        var id = $"run{ticket}{number}";
        var ticketId = env.Tickets[ticket];
        var directory = Path.Combine(Root(env), ticketId, id);
        await Db(env).WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(
                """
                INSERT OR IGNORE INTO ticket_workflow(ticket_id, project_id, col, substate, updated_at) VALUES (@ticketId, @project, 'done', 'idle', 1);
                INSERT INTO step_runs(id, ticket_id, step, attempt, revision, ticket_version, status, started_at)
                VALUES ('step' || @id, @ticketId, 'testing', @number, 1, 1, 'succeeded', @number);
                INSERT INTO test_results(id, ticket_id, step_run_id, revision, ticket_version, config_hash, status, started_at)
                VALUES (@id, @ticketId, 'step' || @id, 1, 1, 'hash', @status, @number);
                """, new
                {
                    id,
                    ticketId,
                    project = env.ProjectId,
                    number,
                    status,
                }, tx);
            foreach (var (path, size) in files.Where(_ => rows))
            {
                await c.ExecuteAsync(
                    """
                    INSERT INTO test_evidence(id, test_result_id, kind, label, relative_path, content_type, size_bytes, created_at)
                    VALUES (@evidenceId, @id, 'other', @path, @relative, 'image/png', @size, 1)
                    """, new
                    {
                        evidenceId = $"{id}-{path}",
                        id,
                        path,
                        relative = $"{ticketId}/{id}/{path}",
                        size,
                    }, tx);
            }
        });
        foreach (var (path, size) in files)
        {
            var full = Path.Combine(directory, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllBytesAsync(full, new byte[size]);
        }

        return id;
    }

    private static Task<JsonElement> ListAsync(SessionsTests.Env env) => env.Ctx.JsonAsync(HttpMethod.Get, "/api/evidence");

    private static Task<JsonElement> DeleteAsync(SessionsTests.Env env, string[] keys, int files, long sizeBytes,
        HttpStatusCode expected = HttpStatusCode.OK) =>
        env.Ctx.JsonAsync(HttpMethod.Post, "/api/evidence/delete", new
        {
            keys,
            files,
            sizeBytes,
        }, expected);

    private static async Task<List<(string Id, bool Deleted)>> RowsAsync(SessionsTests.Env env)
    {
        await using var c = await Db(env).OpenReadAsync();
        return [.. (await c.QueryAsync<(string Id, long? At)>("SELECT id, deleted_at FROM test_evidence ORDER BY id")).Select(r => (r.Id, r.At is not null))];
    }

    private static void Junction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /s /c \"mklink /J \"{link}\" \"{target}\"\"")
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public async Task Overview_counts_the_files_of_every_run_and_files_without_a_run()
    {
        await using var env = await SessionsTests.SetupAsync(tickets: 2);
        await AddRunAsync(env, 1, "failed", files: [("shot.png", 100), (Path.Combine("0", "trace.zip"), 50)]);
        await AddRunAsync(env, 2, "passed", files: ("shot.png", 10));
        await AddRunAsync(env, 1, "passed", ticket: 1);
        Directory.CreateDirectory(Path.Combine(Root(env), "unknown", "run"));
        await File.WriteAllBytesAsync(Path.Combine(Root(env), "unknown", "run", "old.webm"), new byte[7]);
        await File.WriteAllBytesAsync(Path.Combine(Root(env), "stray.log"), new byte[3]);

        var list = await ListAsync(env);

        Assert.Equal((170, 5), (list.GetProperty("totalBytes").GetInt32(), list.GetProperty("totalFiles").GetInt32()));
        var entries = list.GetProperty("entries").EnumerateArray().ToDictionary(e => e.GetProperty("key").GetString()!);
        Assert.Equal([$"{env.Tickets[0]}/run01", $"{env.Tickets[0]}/run02", "stray.log", "unknown/run"], entries.Keys.Order(StringComparer.Ordinal));
        var first = entries[$"{env.Tickets[0]}/run01"];
        Assert.Equal(("test", "PROJ-1", 1, "failed", 2, 150), (first.GetProperty("kind").GetString(), first.GetProperty("issueKey").GetString(),
            first.GetProperty("runNumber").GetInt32(), first.GetProperty("result").GetString(), first.GetProperty("files").GetInt32(),
            first.GetProperty("sizeBytes").GetInt32()));
        Assert.Equal(env.ProjectId, first.GetProperty("projectId").GetString());
        Assert.False(entries["unknown/run"].TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String);
        Assert.Equal(2L * 1024 * 1024 * 1024, list.GetProperty("settings").GetProperty("warnBytes").GetInt64());
    }

    [Fact]
    public async Task Delete_removes_the_files_marks_the_rows_and_keeps_the_result()
    {
        await using var env = await SessionsTests.SetupAsync();
        await AddRunAsync(env, 1, "failed", files: [("shot.png", 100), (Path.Combine("0", "trace.zip"), 50)]);
        await AddRunAsync(env, 2, "passed", files: ("shot.png", 10));
        var key = $"{env.Tickets[0]}/run01";
        var readOnly = Path.Combine(Root(env), env.Tickets[0], "run01", "shot.png");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        File.Delete(Path.Combine(Root(env), env.Tickets[0], "run01", "0", "trace.zip"));

        // What the user saw no longer matches (one file is gone): nothing is deleted.
        var changed = await DeleteAsync(env, [key], 2, 150, HttpStatusCode.Conflict);
        Assert.Equal("evidence_changed", changed.GetProperty("code").GetString());
        Assert.True(File.Exists(readOnly));

        var deleted = await DeleteAsync(env, [key], 1, 100);

        Assert.Equal((1, 100), (deleted.GetProperty("deletedFiles").GetInt32(), deleted.GetProperty("deletedBytes").GetInt32()));
        Assert.Empty(deleted.GetProperty("failures").EnumerateArray());
        Assert.False(Directory.Exists(Path.Combine(Root(env), env.Tickets[0], "run01")));
        Assert.True(File.Exists(Path.Combine(Root(env), env.Tickets[0], "run02", "shot.png")));
        Assert.Equal([("run01-0\\trace.zip", true), ("run01-shot.png", true), ("run02-shot.png", false)], await RowsAsync(env));
        var workflow = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/workflow");
        Assert.Equal(["passed", "failed"], workflow.GetProperty("tests").EnumerateArray().Select(t => t.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task Delete_refuses_a_running_run_and_every_path_that_is_not_in_the_list()
    {
        await using var env = await SessionsTests.SetupAsync();
        await AddRunAsync(env, 1, "running", files: ("shot.png", 100));
        var outside = Path.Combine(Path.GetDirectoryName(Root(env))!, "keep.txt");
        await File.WriteAllTextAsync(outside, "keep");

        var running = await DeleteAsync(env, [$"{env.Tickets[0]}/run01"], 1, 100, HttpStatusCode.Conflict);
        Assert.Equal("evidence_in_use", running.GetProperty("code").GetString());
        foreach (var key in new[] { "../keep.txt", "..\\keep.txt", outside, env.Tickets[0], ".", "" })
        {
            await DeleteAsync(env, [key], 1, 4, HttpStatusCode.Conflict);
        }

        await DeleteAsync(env, [], 0, 0, HttpStatusCode.BadRequest);
        Assert.True(File.Exists(outside));
        Assert.True(File.Exists(Path.Combine(Root(env), env.Tickets[0], "run01", "shot.png")));
    }

    [Fact]
    public async Task Links_are_never_followed_and_a_locked_file_stays_listed()
    {
        await using var env = await SessionsTests.SetupAsync();
        using var outside = new TempDir();
        await File.WriteAllTextAsync(Path.Combine(outside.Path, "precious.txt"), "keep me");
        await AddRunAsync(env, 1, "passed", files: [("shot.png", 100), ("video.webm", 20)]);
        var run = Path.Combine(Root(env), env.Tickets[0], "run01");
        Junction(Path.Combine(run, "link"), outside.Path);
        Junction(Path.Combine(Root(env), "linked-ticket"), outside.Path);

        var list = await ListAsync(env);
        Assert.Equal((2, 120), (list.GetProperty("totalFiles").GetInt32(), list.GetProperty("totalBytes").GetInt32()));
        Assert.Contains(list.GetProperty("entries").EnumerateArray(), e => e.GetProperty("key").GetString() == "linked-ticket" && e.GetProperty("links").GetInt32() == 1);

        JsonElement deleted;
        await using (new FileStream(Path.Combine(run, "video.webm"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            deleted = await DeleteAsync(env, [$"{env.Tickets[0]}/run01", "linked-ticket"], 2, 120);
        }

        Assert.Equal(1, deleted.GetProperty("deletedFiles").GetInt32());
        Assert.Equal(2, deleted.GetProperty("failures").GetArrayLength());
        Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(outside.Path, "precious.txt")));
        Assert.Equal([("run01-shot.png", true), ("run01-video.webm", false)], await RowsAsync(env));
        Assert.True(File.Exists(Path.Combine(run, "video.webm")));
    }

    [Fact]
    public async Task A_link_as_the_evidence_folder_is_not_read()
    {
        await using var env = await SessionsTests.SetupAsync();
        using var outside = new TempDir();
        Directory.CreateDirectory(Path.Combine(outside.Path, "ticket", "run"));
        await File.WriteAllTextAsync(Path.Combine(outside.Path, "ticket", "run", "precious.txt"), "keep me");
        Junction(Root(env), outside.Path);

        var list = await ListAsync(env);

        Assert.Equal(0, list.GetProperty("totalFiles").GetInt32());
        Assert.Contains("is a link", list.GetProperty("problem").GetString(), StringComparison.Ordinal);
        await DeleteAsync(env, ["ticket/run"], 1, 7, HttpStatusCode.Conflict);
        Assert.True(File.Exists(Path.Combine(outside.Path, "ticket", "run", "precious.txt")));
    }

    [Fact]
    public async Task Keeping_the_latest_runs_is_confirmed_applies_to_new_runs_and_never_removes_the_latest()
    {
        await using var env = await SessionsTests.SetupAsync(tickets: 2);
        await AddRunAsync(env, 1, "failed", files: ("a.png", 10));
        await AddRunAsync(env, 2, "passed", files: ("a.png", 20));
        await AddRunAsync(env, 1, "passed", ticket: 1, files: ("a.png", 40));

        await env.Ctx.JsonAsync(HttpMethod.Get, "/api/evidence/retention-preview?keepRuns=0", expected: HttpStatusCode.BadRequest);
        var preview = await env.Ctx.JsonAsync(HttpMethod.Get, "/api/evidence/retention-preview?keepRuns=1");
        Assert.Equal((1, 1, 10), (preview.GetProperty("runs").GetInt32(), preview.GetProperty("files").GetInt32(), preview.GetProperty("sizeBytes").GetInt32()));

        // Without the confirmed numbers nothing is saved or deleted.
        var body = new { warnBytes = 500L * 1024 * 1024, keepRuns = 1, files = 0, sizeBytes = 0 };
        await env.Ctx.JsonAsync(HttpMethod.Put, "/api/evidence/settings", body, HttpStatusCode.Conflict);
        Assert.Equal(3, (await ListAsync(env)).GetProperty("totalFiles").GetInt32());

        var saved = await env.Ctx.JsonAsync(HttpMethod.Put, "/api/evidence/settings", body with { files = 1, sizeBytes = 10 });
        Assert.Equal((500L * 1024 * 1024, 1), (saved.GetProperty("warnBytes").GetInt64(), saved.GetProperty("keepRuns").GetInt32()));
        Assert.Equal((2, 60), ((await ListAsync(env)).GetProperty("totalFiles").GetInt32(), (await ListAsync(env)).GetProperty("totalBytes").GetInt32()));

        // A later run pushes the older one out; a running run is never touched.
        await AddRunAsync(env, 3, "running", files: ("a.png", 80));
        await env.Ctx.F.App.Services.GetRequiredService<EvidenceManager>().ApplyRetentionAsync(env.Tickets[0]);
        // Two tickets imported in the same millisecond have ids in any order.
        Assert.Equal(new[] { $"{env.Tickets[0]}/run03", $"{env.Tickets[1]}/run11" }.Order(StringComparer.Ordinal),
            (await ListAsync(env)).GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("key").GetString()!).Order(StringComparer.Ordinal));

        var off = await env.Ctx.JsonAsync(HttpMethod.Put, "/api/evidence/settings", new { warnBytes = 500L * 1024 * 1024 });
        Assert.False(off.TryGetProperty("keepRuns", out var keep) && keep.ValueKind == JsonValueKind.Number);
    }

    [Fact]
    public async Task Removing_a_ticket_removes_its_evidence_and_only_its_own()
    {
        await using var env = await SessionsTests.SetupAsync(tickets: 2);
        await AddRunAsync(env, 1, "passed", files: ("a.png", 10));
        await AddRunAsync(env, 1, "passed", ticket: 1, files: ("a.png", 40));

        await env.Ctx.JsonAsync(HttpMethod.Delete, $"/api/tickets/{env.Tickets[0]}", expected: HttpStatusCode.NoContent);

        Assert.False(Directory.Exists(Path.Combine(Root(env), env.Tickets[0])));
        Assert.True(File.Exists(Path.Combine(Root(env), env.Tickets[1], "run11", "a.png")));
        Assert.Equal([("run01-a.png", true), ("run11-a.png", false)], await RowsAsync(env));
    }

    [Fact]
    public void Files_outside_the_evidence_folder_can_not_be_reached()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path);
        paths.EnsureCreated();
        var root = Path.Combine(paths.Artifacts, "evidence");
        Directory.CreateDirectory(Path.Combine(root, "t", "r"));
        var secret = Path.Combine(paths.Artifacts, "secret.txt");
        File.WriteAllText(secret, "x");
        File.WriteAllText(Path.Combine(root, "t", "other.txt"), "x");
        var files = new EvidenceFiles(paths, root);

        foreach (var key in new[] { "..", "../secret.txt", "t/../../secret.txt", secret, "", "t//r", "t/r:stream" })
        {
            Assert.True(files.Delete(key).FailedFiles == 1, key);
        }

        Assert.True(File.Exists(secret));
        Assert.False(files.Exists("t/r", "../secret.txt"));
        Assert.False(files.Exists("t/r", "t/other.txt"), "a row may only name files of its own run");
    }
}
