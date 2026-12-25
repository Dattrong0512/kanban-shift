using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.BrowserQa;
using KanbanShift.Modules.FormalVerification;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

/// <summary>
/// The Verification tab and the Browser QA settings in a real browser. The tools are fake, unless KANBANSHIFT_Z3 and KANBANSHIFT_PLAYWRIGHT_CLI name the real
/// ones. KANBANSHIFT_SCREENSHOTS saves pictures.
/// </summary>
public sealed class TestingBrowserTest
{
    [Fact]
    public async Task A_user_sets_up_an_application_checks_the_rules_and_runs_browser_qa()
    {
        if (Environment.GetEnvironmentVariable("KANBANSHIFT_E2E") != "1")
        {
            Assert.Skip("Set KANBANSHIFT_E2E=1 after building web and installing Playwright Chromium.");
        }

        using var tool = FakeAgent.Create(ProviderKind.ClaudeCode, new
        {
        });
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc, configure: s =>
        {
            s.AddSingleton(new BrowserQaOptions
            {
                CliPath = Environment.GetEnvironmentVariable("KANBANSHIFT_PLAYWRIGHT_CLI") ?? tool.Exe,
                BrowserChannel = "msedge",
            });
            s.AddSingleton(new FormalVerificationOptions
            {
                SolverPath = Environment.GetEnvironmentVariable("KANBANSHIFT_Z3") ?? tool.Exe,
            });
        });
        await env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>().WriteAsync((c, tx) => c.ExecuteAsync(
            """
            INSERT OR REPLACE INTO ticket_workflow(ticket_id, project_id, col, substate, workspace_path, updated_at)
            VALUES (@ticket, @project, 'done', 'idle', @path, 1)
            """, new
            {
                ticket = env.Tickets[0],
                project = env.ProjectId,
                path = env.Repo.Path,
            }, tx));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
        listener.Stop();
        var export = Check("Export", "sat sat", "Only a premium user can export.", "(=> exported premium)");
        var limit = Check("Row limit", "sat unsat", "An export has at most 100 rows.", "(<= rows 100)");
        WorkflowTests.Script(env.Claude,
            Answer("Write the formal checks", export(""), limit("")),
            Answer("Z3 checked your models", export("A default user opens the export link directly."), limit("")),
            new
            {
                match = "Test this ticket in the browser now",
                text = "Done.",
                mcp = new object[]
                {
                    Call("qa_open", new { path = "/" }),
                    Call("qa_switch", new { window = "W2" }),
                    Call("qa_screenshot", new { label = "Start page" }),
                    Call("qa_report_bug", new
                    {
                        title = "A default user can export",
                        severity = "high",
                        criterion = "AC-1",
                        steps = new[] { "Sign in as Default User", "Open the export link" },
                        expected = "The export is refused",
                        actual = "The file is downloaded",
                        screenshot = "screenshot-01.png",
                    }),
                    Call("qa_finish", new
                    {
                        summary = "Tried the case of the solver in two windows.",
                        criteria = new[] { new { id = "AC-1", result = "failed" }, new { id = "AC-2", result = "passed" } },
                    }),
                },
            });

        var errors = await BrowserWorkflowTest.RunNodeAsync("e2e/testing.mjs", new
        {
            origin = env.Ctx.F.Origin,
            token = env.Ctx.F.IssueToken(),
            command = $"\"{tool.Exe}\" --serve {port}",
            url = $"http://127.0.0.1:{port}/",
            output = Environment.GetEnvironmentVariable("KANBANSHIFT_SCREENSHOTS"),
        });

        Assert.True(errors is null, errors);
    }

    private static Func<string, object> Check(string title, string solver, string rule, string claim) => explanation => new
    {
        title,
        criterion = "AC-1",
        rule,
        source = "export.ts:12",
        declarations = $"; z3: {solver}\n; model: ((define-fun premium () Bool false) (define-fun exported () Bool true) (define-fun rows () Int 0))\n"
                       + "(declare-const premium Bool)\n(declare-const exported Bool)\n(declare-const rows Int)",
        assumptions = "(assert exported) ; export.ts:12\n(assert (and (<= 0 rows) (<= rows 100))) ; export.ts:20",
        claim,
        explanation,
    };

    private static object Answer(string match, params object[] checks) => new
    {
        match,
        structured = new
        {
            summary = "Checked who can export and how much.",
            checks,
        },
    };

    private static object Call(string name, object arguments) => new
    {
        name,
        arguments,
    };
}
