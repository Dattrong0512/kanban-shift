using System.Diagnostics;
using System.Text.Json;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

public sealed class BrowserWorkflowTest
{
    [Fact]
    public async Task Browser_imports_and_delivers_a_ticket_without_pushing()
    {
        if (Environment.GetEnvironmentVariable("KANBANSHIFT_E2E") != "1")
        {
            Assert.Skip("Set KANBANSHIFT_E2E=1 after building web and installing Playwright Chromium.");
        }

        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        env.Ctx.Fake.AddIssue("PROJ-2", "Add email validation", WithAc);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification",
            new { name = "check", command = "if not exist login.txt exit /b 1", timeoutSeconds = 30, required = true });
        Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Login", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = Plan },
            new { match = "Current step: PlanReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new
            {
                match = "Current step: Implement.",
                structured = new { summary = "Added the form.", filesChanged = new[] { "login.txt" } },
                writeFiles = new Dictionary<string, string> { ["login.txt"] = "validate email" },
            },
            new { match = "Current step: CodeReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) });

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "kanban-shift.slnx")))
        {
            root = root.Parent;
        }

        var start = new ProcessStartInfo("node", "e2e/workflow.mjs")
        {
            WorkingDirectory = Path.Combine(root!.FullName, "web"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            KillOnParentExit = true,
        };
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { origin = env.Ctx.F.Origin, token = env.Ctx.F.IssueToken() }));
        process.StandardInput.Close();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }

        Assert.True(process.ExitCode == 0, await errors);
        Assert.Equal("initial", (await env.Repo.GitAsync("log", "-1", "--format=%s")).Trim());
        Assert.Equal("main", (await GitTestRepo.RunAsync(env.Repo.RemotePath, "branch", "--format=%(refname:short)")).Trim());
    }
}
