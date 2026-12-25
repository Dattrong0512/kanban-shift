using System.Text;
using System.Text.Json;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.TestRuns;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanShift.Tests;

/// <summary>D34: what is added to a command, and which cases and files are kept from its report.</summary>
public sealed class TestRunCollectorTests : IAsyncLifetime
{
    private readonly TempDir _home = new();
    private readonly TempDir _workspace = new();
    private readonly SecretRedactor _redactor = new();
    private TestDb _db = null!;
    private EvidencePaths _paths = null!;
    private TestRunCollector _collector = null!;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDb.CreateAsync();
        _paths = new EvidencePaths(_home.AppPaths);
        _collector = new TestRunCollector(_paths, _db.Db, _redactor, TimeProvider.System, NullLogger<TestRunCollector>.Instance);
        File.WriteAllText(Path.Combine(_workspace.Path, "playwright.config.ts"), "export default {}");
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        _workspace.Dispose();
        _home.Dispose();
    }

    private TestRunContext Run(string mode = EvidenceModes.All) => new("result", "project", "ticket", 1, 1, _workspace.Path, null, "f",
        _paths.ForRun("ticket", "result"), new ProjectWorkflowSettingsDto { EvidenceMode = mode });

    private static VerificationCommandDto Command(string text, string? report = null) => new("c", "tests", text, "", 600, true, "user", "approved") { ReportPath = report };

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private static object Spec(string title, string status, object[] results) => new
    {
        title,
        file = "a.spec.ts",
        line = 3,
        tests = new[] { new { projectName = "chromium", status, results } },
    };

    private async Task<CollectedTests> CollectPlaywrightAsync(object[] specs, Action<PreparedTestCommand>? files = null)
    {
        var command = Command("npx playwright test");
        var prepared = await _collector.PrepareAsync(Run(), command, 0, CancellationToken.None);
        files?.Invoke(prepared);
        var report = Json(new { config = new { rootDir = _workspace.Path }, suites = new[] { new { title = "a.spec.ts", specs } } })
            .Replace("EVIDENCE", prepared.EvidenceDirectory.Replace("\\", "\\\\", StringComparison.Ordinal), StringComparison.Ordinal);
        await File.WriteAllTextAsync(Path.Combine(prepared.EvidenceDirectory, "report.json"), report);
        return await _collector.CollectAsync(Run(), command, prepared, "", CancellationToken.None);
    }

    [Fact]
    public async Task Playwright_gets_one_config_option_and_nothing_is_written_into_the_workspace()
    {
        var before = Directory.GetFileSystemEntries(_workspace.Path, "*", SearchOption.AllDirectories);
        var prepared = await _collector.PrepareAsync(Run(EvidenceModes.Failures), Command("npx playwright test"), 2, CancellationToken.None);

        var config = Path.Combine(_paths.ForRun("ticket", "result"), "2", "playwright.config.cjs");
        Assert.Equal($"npx playwright test --config \"{config}\"", prepared.CommandLine);
        Assert.Null(prepared.Environment);
        var text = await File.ReadAllTextAsync(config);
        Assert.Contains("\"evidence\":\"failures\"", text, StringComparison.Ordinal);
        Assert.Contains("playwright.config.ts", text, StringComparison.Ordinal);
        Assert.Equal(before, Directory.GetFileSystemEntries(_workspace.Path, "*", SearchOption.AllDirectories));

        // A reporter option on the command would drop the added report.
        var line = await _collector.PrepareAsync(Run(), Command("npx playwright test --reporter=line"), 3, CancellationToken.None);
        Assert.EndsWith(" --reporter=line,json", line.CommandLine, StringComparison.Ordinal);
        Assert.EndsWith("report.json", line.Environment!["PLAYWRIGHT_JSON_OUTPUT_NAME"], StringComparison.Ordinal);

        var other = await _collector.PrepareAsync(Run(), Command("echo ok"), 4, CancellationToken.None);
        Assert.Equal(("echo ok", null), (other.CommandLine, other.Report));

        var dotnet = await _collector.PrepareAsync(Run(), Command("dotnet test"), 5, CancellationToken.None);
        Assert.Equal($"dotnet test --logger trx --results-directory \"{dotnet.EvidenceDirectory}\"", dotnet.CommandLine);
    }

    [Fact]
    public async Task Evidence_is_labelled_and_everything_else_is_deleted()
    {
        var collected = await CollectPlaywrightAsync(
        [
            Spec("fails @AC-03", "unexpected",
            [
                new
                {
                    status = "failed", duration = 40,
                    error = new { message = "Expected: 1\nReceived: 2", location = new { file = Path.Combine(_workspace.Path, "a.spec.ts"), line = 9 } },
                    attachments = new object[]
                    {
                        new { name = "screenshot", contentType = "image/png", path = Path.Combine("EVIDENCE", "output", "a", "shot.png") },
                        new { name = "trace", contentType = "application/zip", path = Path.Combine("EVIDENCE", "output", "a", "trace.zip") },
                        new { name = "page", contentType = "image/png", path = Path.Combine("EVIDENCE", "output", "a", "page.html") },
                        new { name = "before", contentType = "image/png", body = Convert.ToBase64String([1, 2, 3]) },
                    },
                },
            ]),
        ], prepared =>
        {
            var output = Path.Combine(prepared.EvidenceDirectory, "output", "a");
            Directory.CreateDirectory(output);
            foreach (var name in new[] { "shot.png", "trace.zip", "page.html", "unused.webm" })
            {
                File.WriteAllText(Path.Combine(output, name), name);
            }
        });

        var (test, evidence) = Assert.Single(collected.Cases);
        Assert.Equal(("failed", "a.spec.ts", 9, "1", "2", 40L), (test.Status, test.File, test.Line, test.Expected, test.Actual, test.DurationMs));
        Assert.Equal(["AC-3"], test.CriterionIds);
        Assert.Equal([("screenshot", "Screenshot", "image/png"), ("trace", "Trace", "application/zip"), ("other", "page", "application/octet-stream"),
            ("screenshot", "Before", "image/png")], evidence.Select(e => (e.Kind, e.Label, e.ContentType)));
        Assert.All(evidence, e => Assert.True(File.Exists(Path.Combine(_paths.Root, e.RelativePath)), e.RelativePath));

        // The raw report, the config and files no test points at are gone.
        var left = Directory.GetFiles(_paths.Root, "*", SearchOption.AllDirectories);
        Assert.Equal(4, left.Length);
        Assert.DoesNotContain(left, f => f.EndsWith(".json", StringComparison.Ordinal) || f.EndsWith(".cjs", StringComparison.Ordinal) || f.EndsWith(".webm", StringComparison.Ordinal));
        Assert.Equal((1, false), (collected.Summary!.Failed, collected.RunUnchanged));
    }

    [Fact]
    public async Task A_report_cannot_pull_in_files_from_the_rest_of_the_computer()
    {
        var secret = Path.Combine(_home.Path, "secret.png");
        await File.WriteAllTextAsync(secret, "secret");
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "config.txt"), "workspace text");
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "shot.png"), "png");

        var collected = await CollectPlaywrightAsync(
        [
            Spec("a", "expected",
            [
                new
                {
                    status = "passed",
                    attachments = new object[]
                    {
                        new { name = "screenshot", path = secret },
                        new { name = "screenshot", path = Path.Combine("EVIDENCE", "..", "..", "..", "..", "..", "secret.png") },
                        new { name = "log", path = Path.Combine(_workspace.Path, "config.txt") },
                        new { name = "screenshot", path = "\\\\server\\share\\x.png" },
                        new { name = "screenshot", path = Path.Combine(_workspace.Path, "shot.png") },
                    },
                },
            ]),
        ]);

        // Only the picture from the workspace is kept, as a copy.
        var kept = Assert.Single(Assert.Single(collected.Cases).Evidence);
        Assert.Equal("png", await File.ReadAllTextAsync(Path.Combine(_paths.Root, kept.RelativePath)));
        Assert.True(File.Exists(Path.Combine(_workspace.Path, "shot.png")));
        Assert.Contains(collected.Summary!.Notes, n => n.StartsWith("4 evidence files were not kept", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Large_runs_are_cut_with_failed_tests_first_and_the_totals_stay_true()
    {
        var specs = Enumerable.Range(0, TestRunCollector.MaxCases + 500)
            .Select(i => Spec("t" + i, i >= TestRunCollector.MaxCases + 400 ? "unexpected" : "expected", [new { status = "x", duration = 1 }])).ToArray();
        var collected = await CollectPlaywrightAsync(specs);

        Assert.Equal(TestRunCollector.MaxCases, collected.Cases.Count);
        Assert.Equal(100, collected.Cases.Count(c => c.Case.Status == "failed"));
        Assert.Equal((5_400, 100, TestRunCollector.MaxCases), (collected.Summary!.Passed, collected.Summary.Failed, collected.Summary.Stored));
        Assert.Contains(collected.Summary.Notes, n => n.StartsWith("Only 5000 of 5500 tests are stored", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Text_is_redacted_before_it_is_cut()
    {
        const string Secret = "hunter2-hunter2-hunter2";
        _redactor.Register(Secret);
        var message = new string('x', 7_990) + Secret + new string('y', 500);
        var collected = await CollectPlaywrightAsync([Spec("uses " + Secret, "unexpected",
            [new { status = "failed", error = new { message }, stdout = new[] { new { text = "token " + Secret } } }])]);

        var (test, evidence) = Assert.Single(collected.Cases);
        Assert.DoesNotContain("hunter2", Json(test), StringComparison.Ordinal);
        var log = Assert.Single(evidence);
        Assert.Equal("Log", log.Label);
        Assert.DoesNotContain("hunter2", await File.ReadAllTextAsync(Path.Combine(_paths.Root, log.RelativePath)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_test_or_a_clash_with_the_recording_asks_for_the_unchanged_command()
    {
        var command = Command("npx playwright test");
        var prepared = await _collector.PrepareAsync(Run(), command, 0, CancellationToken.None);
        var missing = await _collector.CollectAsync(Run(), command, prepared, "", CancellationToken.None);
        Assert.True(missing.RunUnchanged);
        Assert.Equal(["The command left no test report."], missing.Summary!.Notes);
        Assert.False(Directory.Exists(prepared.EvidenceDirectory));

        Assert.True((await CollectPlaywrightAsync([])).RunUnchanged);

        var clash = await CollectPlaywrightAsync([Spec("own trace", "unexpected",
            [new { status = "failed", error = new { message = "tracing.start: Tracing has been already started" } }])]);
        Assert.True(clash.RunUnchanged);
        Assert.Empty(clash.Cases);

        // A command that ran as approved never runs twice.
        var plain = await _collector.PrepareAsync(Run(), Command("echo ok"), 1, CancellationToken.None);
        Assert.False((await _collector.CollectAsync(Run(), Command("echo ok"), plain, "", CancellationToken.None)).RunUnchanged);
    }

    [Fact]
    public async Task A_report_path_reads_only_files_this_run_wrote()
    {
        var command = Command("run tests", "out/*.xml");
        Directory.CreateDirectory(Path.Combine(_workspace.Path, "out"));
        var old = Path.Combine(_workspace.Path, "out", "old.xml");
        await File.WriteAllTextAsync(old, "<testsuite><testcase name=\"old\"/></testsuite>");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddMinutes(-5));

        var prepared = await _collector.PrepareAsync(Run(), command, 0, CancellationToken.None);
        Assert.Equal("run tests", prepared.CommandLine);
        var stale = await _collector.CollectAsync(Run(), command, prepared, "", CancellationToken.None);
        Assert.Empty(stale.Cases);
        Assert.Contains("from an earlier run", Assert.Single(stale.Summary!.Notes), StringComparison.Ordinal);
        Assert.False(stale.RunUnchanged);

        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "out", "new.xml"), TestReportReaderTests.Fixture("vitest-junit.xml"), Encoding.UTF8);
        var collected = await _collector.CollectAsync(Run(), command, prepared, "", CancellationToken.None);
        Assert.Equal(4, collected.Cases.Count);
        Assert.Equal(["AC-2"], collected.Cases[0].Case.CriterionIds);
        Assert.Contains(collected.Summary!.Notes, n => n.StartsWith("1 report file was not written by this run", StringComparison.Ordinal));
        Assert.True(File.Exists(old), "the user's files stay");
    }
}
