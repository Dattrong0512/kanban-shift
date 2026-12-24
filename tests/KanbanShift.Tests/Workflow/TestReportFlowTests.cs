using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>D34 end to end: an approved command leaves single tests, evidence, history and a report in the ticket.</summary>
public sealed class TestReportFlowTests
{
    /// <summary>
    /// A stand-in for Playwright in the repository. It writes the report of the test next to the config it was given, like the JSON
    /// reporter does, and one screenshot, video and trace. Without that config it only returns its exit code.
    /// </summary>
    private const string FakeRunner = """
        param([Parameter(ValueFromRemainingArguments = $true)][string[]]$words)
        $control = 'CONTROL'
        Add-Content -LiteralPath (Join-Path $control 'calls.txt') -Value ($words -join ' ')
        $at = [Array]::IndexOf($words, '--config')
        if ($at -ge 0)
        {
            $dir = Split-Path -Parent $words[$at + 1]
            $out = Join-Path $dir 'output\a'
            New-Item -ItemType Directory -Force $out | Out-Null
            [IO.File]::WriteAllText((Join-Path $out 'shot.png'), 'png-bytes')
            [IO.File]::WriteAllText((Join-Path $out 'video.webm'), '0123456789')
            [IO.File]::WriteAllText((Join-Path $out 'trace.zip'), 'zip')
            [IO.File]::WriteAllText((Join-Path $out 'page.html'), '<script>alert(1)</script>')
            $report = Join-Path $control 'report.json'
            if (Test-Path $report)
            {
                $text = [IO.File]::ReadAllText($report).Replace('EVIDENCE', $dir.Replace('\', '\\')).Replace('WORKSPACE', (Get-Location).Path.Replace('\', '\\'))
                [IO.File]::WriteAllText((Join-Path $dir 'report.json'), $text)
            }
            exit [int][IO.File]::ReadAllText((Join-Path $control 'exit.txt'))
        }
        $plain = Join-Path $control 'plain-exit.txt'
        if (Test-Path $plain) { exit [int][IO.File]::ReadAllText($plain) }
        exit 0
        """;

    private static object[] Agent =>
    [
        new { match = "Current step: Explain.", structured = new { summary = "Sign-in form.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
        new { match = "Current step: Plan.", structured = Plan },
        new { match = "Current step: PlanReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
        new { match = "Current step: Implement.", structured = new { summary = "Done.", filesChanged = Array.Empty<string>(), findingResponses = Responses } },
        new { match = "Current step: CodeReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
    ];

    private static async Task<(SessionsTests.Env Env, string Control)> SetupAsync(string command = "tools\\playwright.cmd test")
    {
        var env = await SessionsTests.SetupAsync(description: WithAc);
        var control = Path.Combine(env.Repo.Root, "control");
        Directory.CreateDirectory(control);
        env.Repo.Write("playwright.config.ts", "export default {}");
        env.Repo.Write("tests/shop.spec.ts", string.Join('\n', Enumerable.Range(1, 40).Select(i => "// line " + i)));
        env.Repo.Write("tools/playwright.cmd", "@powershell -NoProfile -ExecutionPolicy Bypass -File \"%~dp0fake.ps1\" %*\r\n");
        env.Repo.Write("tools/fake.ps1", FakeRunner.Replace("CONTROL", control, StringComparison.Ordinal));
        await env.Repo.GitAsync("add", "-A");
        await env.Repo.GitAsync("commit", "-q", "-m", "tests");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new { name = "e2e", command });
        Script(env.Claude, Agent);
        return (env, control);
    }

    private static object Test(string title, string status, string? error = null) => new
    {
        title,
        file = "tests/shop.spec.ts",
        line = 20,
        tests = new[]
        {
            new
            {
                projectName = "chromium",
                status,
                results = (status == "flaky" ? new[] { "failed", "passed" } : [status == "expected" ? "passed" : "failed"]).Select(result => new
                {
                    status = result,
                    duration = 120,
                    error = error is null || result == "passed" ? null : new { message = error, location = new { file = "WORKSPACE\\tests\\shop.spec.ts", line = 22 } },
                    attachments = new[]
                    {
                        new { name = "screenshot", path = "EVIDENCE\\output\\a\\shot.png" },
                        new { name = "video", path = "EVIDENCE\\output\\a\\video.webm" },
                        new { name = "trace", path = "EVIDENCE\\output\\a\\trace.zip" },
                        new { name = "page", path = "EVIDENCE\\output\\a\\page.html" },
                    },
                }),
            },
        },
    };

    private static void Report(string control, int exit, params object[] specs)
    {
        File.WriteAllText(Path.Combine(control, "exit.txt"), exit.ToString(System.Globalization.CultureInfo.InvariantCulture));
        File.WriteAllText(Path.Combine(control, "report.json"), JsonSerializer.Serialize(new
        {
            config = new { rootDir = "WORKSPACE" },
            suites = new[] { new { title = "shop.spec.ts", specs } },
        }));
    }

    private static string Url(SessionsTests.Env env, string path) => $"/api/tickets/{env.Tickets[0]}/workflow/{path}";

    private static Task<JsonElement> GetAsync(SessionsTests.Env env, string path, HttpStatusCode expected = HttpStatusCode.OK) =>
        env.Ctx.JsonAsync(HttpMethod.Get, Url(env, path), expected: expected);

    private static async Task<HttpResponseMessage> DownloadAsync(SessionsTests.Env env, string path, string? range = null)
    {
        using var client = env.Ctx.F.Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, Url(env, path));
        request.Headers.Add("Cookie", env.Ctx.Cookie);
        if (range is not null)
        {
            request.Headers.Range = RangeHeaderValue.Parse(range);
        }

        return await client.SendAsync(request);
    }

    [Fact]
    public async Task Failed_run_shows_the_regression_with_evidence_history_code_and_a_safe_report()
    {
        var (env, control) = await SetupAsync();
        await using var _ = env;
        const string Hostile = "total <script>alert(1)</script> | `x` @AC-02";
        Report(control, 0, Test("pays @AC-01", "expected"), Test(Hostile, "expected"));

        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        var w = await WaitAsync(env, "done/idle");
        var first = w.GetProperty("tests")[0];

        // "passed" and not "stale": the evidence run changed nothing in the workspace.
        Assert.Equal(("passed", 1), (first.GetProperty("status").GetString(), first.GetProperty("runNumber").GetInt32()));
        Assert.Equal(2, first.GetProperty("commands")[0].GetProperty("tests").GetProperty("passed").GetInt32());
        Assert.Equal("tools\\playwright.cmd test", first.GetProperty("commands")[0].GetProperty("command").GetString());
        Assert.StartsWith("test --config ", (await File.ReadAllLinesAsync(Path.Combine(control, "calls.txt")))[0], StringComparison.Ordinal);

        // The same test fails in the next run, another one is flaky. Three failures would end the loop; one passing run is enough here.
        Report(control, 1, Test("pays @AC-01", "flaky", "slow"), Test(Hostile, "unexpected", "Expected: 3\nReceived: 2"));
        var workspace = w.GetProperty("workspacePath").GetString()!;
        await File.WriteAllTextAsync(Path.Combine(workspace, "manual.txt"), "edited");
        await WaitAsync(env, "testing/awaitingUser");
        await env.Ctx.JsonAsync(HttpMethod.Post, Url(env, "runTests"));
        JsonElement failed = default;
        for (var i = 0; i < 300 && failed.ValueKind == JsonValueKind.Undefined; i++)
        {
            await Task.Delay(100);
            var tests = (await WorkflowTests.GetAsync(env)).GetProperty("tests").EnumerateArray();
            failed = tests.FirstOrDefault(t => t.GetProperty("status").GetString() == "failed");
        }

        Assert.Equal(2, failed.GetProperty("runNumber").GetInt32());
        var id = failed.GetProperty("id").GetString()!;
        var rows = (await GetAsync(env, $"tests/{id}/cases")).EnumerateArray().ToList();
        Assert.Equal(["failed", "flaky"], rows.Select(r => r.GetProperty("status").GetString()));
        Assert.Equal([true, false], rows.Select(r => r.GetProperty("regression").GetBoolean()));
        Assert.Equal("AC-2", rows[0].GetProperty("criterionIds")[0].GetString());

        var caseId = rows[0].GetProperty("id").GetString()!;
        var detail = await GetAsync(env, $"test-cases/{caseId}");
        var test = detail.GetProperty("case");
        Assert.Equal(("3", "2", "tests/shop.spec.ts", 22), (test.GetProperty("expected").GetString(), test.GetProperty("actual").GetString(),
            test.GetProperty("file").GetString(), test.GetProperty("line").GetInt32()));
        Assert.Equal([(2, "failed"), (1, "passed")], detail.GetProperty("history").EnumerateArray()
            .Select(h => (h.GetProperty("runNumber").GetInt32(), h.GetProperty("status").GetString()!)));
        var code = await GetAsync(env, $"test-cases/{caseId}/code");
        Assert.Equal((10, 22), (code.GetProperty("firstLine").GetInt32(), code.GetProperty("line").GetInt32()));
        Assert.StartsWith("// line 10\n", code.GetProperty("text").GetString(), StringComparison.Ordinal);

        // Evidence: pictures and videos play in the page, everything else is a download that the browser never runs.
        var evidence = detail.GetProperty("evidence").EnumerateArray().ToDictionary(e => e.GetProperty("label").GetString()!, e => e.GetProperty("id").GetString()!);
        Assert.Equal(["Screenshot", "Trace", "Video", "page"], evidence.Keys.Order(StringComparer.Ordinal));
        using (var video = await DownloadAsync(env, "evidence/" + evidence["Video"], "bytes=2-4"))
        {
            Assert.Equal((HttpStatusCode.PartialContent, "video/webm", "234"), (video.StatusCode, video.Content.Headers.ContentType!.ToString(), await video.Content.ReadAsStringAsync()));
            Assert.Equal("nosniff", video.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Null(video.Content.Headers.ContentDisposition);
        }

        using (var page = await DownloadAsync(env, "evidence/" + evidence["page"]))
        {
            Assert.Equal(("application/octet-stream", "attachment"), (page.Content.Headers.ContentType!.ToString(), page.Content.Headers.ContentDisposition!.DispositionType));
            Assert.Contains("sandbox", page.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        }

        // Ids of another ticket or unknown ids are never served.
        Assert.Equal(HttpStatusCode.NotFound, (await env.Ctx.SendAsync(HttpMethod.Get, $"/api/tickets/other/workflow/evidence/{evidence["Video"]}")).StatusCode);
        await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/other/workflow/test-cases/{caseId}", expected: HttpStatusCode.NotFound);
        await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/other/workflow/tests/{id}/cases", expected: HttpStatusCode.NotFound);
        await GetAsync(env, "evidence/..%2f..%2fdata", HttpStatusCode.NotFound);

        // A stored path that leaves the evidence folder is refused, and a deleted file says so.
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        await db.WriteAsync((c, tx) => c.ExecuteAsync("UPDATE test_evidence SET relative_path = '..\\..\\config.json' WHERE id = @id", new { id = evidence["Trace"] }, tx));
        await GetAsync(env, "evidence/" + evidence["Trace"], HttpStatusCode.NotFound);
        await db.WriteAsync((c, tx) => c.ExecuteAsync("UPDATE test_evidence SET deleted_at = 1 WHERE id = @id", new { id = evidence["Screenshot"] }, tx));
        Assert.Equal("evidence_deleted", (await GetAsync(env, "evidence/" + evidence["Screenshot"], HttpStatusCode.Gone)).GetProperty("code").GetString());

        // Export: escaped text only, and Jira text can stay out.
        using var html = await DownloadAsync(env, "verification-report?format=html");
        var page2 = await html.Content.ReadAsStringAsync();
        Assert.Equal(("attachment", "verification-PROJ-1.html"), (html.Content.Headers.ContentDisposition!.DispositionType, html.Content.Headers.ContentDisposition.FileName));
        Assert.DoesNotContain("<script", page2, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;", page2, StringComparison.Ordinal);
        Assert.Contains("Reviewed by the same agent", page2, StringComparison.Ordinal);
        Assert.Contains("User can sign in with email and password", page2, StringComparison.Ordinal);
        foreach (var hidden in new[] { "video.webm", "trace.zip", "shot.png", "/evidence/" })
        {
            Assert.DoesNotContain(hidden, page2, StringComparison.Ordinal);
        }

        using var md = await DownloadAsync(env, "verification-report?format=md&jira=false");
        var text = await md.Content.ReadAsStringAsync();
        Assert.StartsWith("# Verification report PROJ-1\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", text, StringComparison.Ordinal);
        Assert.DoesNotContain("User can sign in", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Sign in PROJ-1", text, StringComparison.Ordinal);
        Assert.Contains("Previously passed in run \\#1", text, StringComparison.Ordinal);
        Assert.Contains("| manual.txt | new |", text, StringComparison.Ordinal);
        await GetAsync(env, "verification-report?format=exe", HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task When_the_added_options_break_the_run_the_approved_command_decides()
    {
        var (env, control) = await SetupAsync();
        await using var _ = env;

        // With the config the runner fails without a report. As approved it passes.
        await File.WriteAllTextAsync(Path.Combine(control, "exit.txt"), "1");
        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        var w = await WaitAsync(env, "done/idle");

        var run = Assert.Single(w.GetProperty("tests").EnumerateArray());
        Assert.Equal("passed", run.GetProperty("status").GetString());
        var command = run.GetProperty("commands")[0];
        Assert.Equal((0, "The command left no test report."), (command.GetProperty("exitCode").GetInt32(), command.GetProperty("tests").GetProperty("notes")[0].GetString()));
        Assert.Empty(run.GetProperty("cases").EnumerateArray());
        var calls = await File.ReadAllLinesAsync(Path.Combine(control, "calls.txt"));
        Assert.Equal(2, calls.Length);
        Assert.Equal("test", calls[1]);
    }

    [Fact]
    public async Task A_failure_without_the_added_options_stays_a_failure()
    {
        var (env, control) = await SetupAsync();
        await using var _ = env;
        await File.WriteAllTextAsync(Path.Combine(control, "exit.txt"), "1");
        await File.WriteAllTextAsync(Path.Combine(control, "plain-exit.txt"), "3");

        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);

        // Nobody named a cause, so the user decides (D35).
        var w = await WaitAsync(env, "testing/awaitingUser");
        Assert.Equal("testCauseUnknown", w.GetProperty("reason").GetString());
        var run = Assert.Single(w.GetProperty("tests").EnumerateArray());
        Assert.Equal("failed", run.GetProperty("status").GetString());
        Assert.Equal(3, run.GetProperty("commands")[0].GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task The_workflow_payload_stays_small_for_large_runs_and_a_passing_exit_code_wins_over_the_report()
    {
        var (env, control) = await SetupAsync();
        await using var _ = env;
        Report(control, 0, [.. Enumerable.Range(0, 3_000).Select(i => Test($"case {i}", i == 2_999 ? "unexpected" : "expected", i == 2_999 ? new string('e', 6_000) : null))]);

        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        var w = await WaitAsync(env, "done/idle");
        var run = w.GetProperty("tests")[0];
        var cases = run.GetProperty("cases").EnumerateArray().ToList();
        Assert.Equal(200, cases.Count);
        Assert.Equal(("case 2999", 500), (cases[0].GetProperty("title").GetString(), cases[0].GetProperty("error").GetString()!.Length));
        Assert.True(run.GetRawText().Length < 200_000, $"payload: {run.GetRawText().Length}");
        Assert.Equal(3_000, run.GetProperty("commands")[0].GetProperty("tests").GetProperty("total").GetInt32());
        Assert.Equal(3_000, (await GetAsync(env, $"tests/{run.GetProperty("id").GetString()}/cases")).GetArrayLength());
    }

    [Fact]
    public async Task Report_path_is_checked_and_stored_and_does_not_make_older_results_stale()
    {
        await using var env = await SessionsTests.SetupAsync();
        async Task<JsonElement> AddAsync(string command, string? reportPath, HttpStatusCode expected = HttpStatusCode.OK) =>
            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new { name = "n", command, reportPath }, expected);

        foreach (var bad in new[] { "..\\out.xml", "C:\\out.xml", "/out.xml", "a/../../b.xml", "report.html", "a:b.xml", "\\\\server\\x.xml" })
        {
            await AddAsync("x", bad, HttpStatusCode.BadRequest);
        }

        var added = await AddAsync("npm test", " .\\out\\*.xml ");
        Assert.Equal("out/*.xml", added.GetProperty("reportPath").GetString());
        Assert.Equal(JsonValueKind.Null, (await AddAsync("npm run lint", "")).GetProperty("reportPath").ValueKind);

        var plain = new Modules.Workflow.Contracts.VerificationCommandDto("1", "n", "c", "", 600, true, "user", "approved");
        Assert.Equal(Modules.Workflow.VerificationCommands.ConfigHash([plain]), Modules.Workflow.VerificationCommands.ConfigHash([plain with { ReportPath = "a.xml" }]));
    }
}
