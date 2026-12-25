using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.BrowserQa;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

/// <summary>
/// A real agent, the real Playwright CLI and a real browser test a small local page. Opt in with KANBANSHIFT_LIVE=claudeCode, codex, geminiCli
/// or all, and KANBANSHIFT_PLAYWRIGHT_CLI. It uses the plan of the signed-in agent.
/// </summary>
public sealed class LiveBrowserQaTest(ITestOutputHelper output)
{
    [Theory]
    [InlineData("claudeCode")]
    [InlineData("codex")]
    [InlineData("geminiCli")]
    public async Task An_agent_tests_the_page_with_the_tools_of_the_host(string provider)
    {
        var selected = Environment.GetEnvironmentVariable("KANBANSHIFT_LIVE");
        var script = Environment.GetEnvironmentVariable("KANBANSHIFT_PLAYWRIGHT_CLI");
        if ((selected != provider && selected != "all") || string.IsNullOrEmpty(script) || Environment.GetEnvironmentVariable("CI") == "true")
        {
            Assert.Skip($"Opt in with KANBANSHIFT_LIVE={provider} and KANBANSHIFT_PLAYWRIGHT_CLI outside CI.");
        }

        Assert.True(ProviderWireNames.TryParse(provider, out var kind));
        using var app = FakeAgent.Create(ProviderKind.ClaudeCode, new { });
        await using var env = await SessionsTests.SetupAsync(configure: s =>
        {
            s.AddSingleton(new BrowserQaOptions
            {
                CliPath = script,
                TimeLimit = TimeSpan.FromMinutes(4),
            });
            s.AddSingleton(new ProviderOptions
            {
                CodexHomeOverride = kind == ProviderKind.Codex ? ProviderCatalog.CodexHome(AppPaths.Default()) : null,
            });
        }, description: "The page has a name field and a Save button.\n\n## Acceptance Criteria\n- The page has a field to type in\n- A click on the button changes the page");
        var executable = ProviderLocator.Find(kind);
        Assert.NotNull(executable);
        await env.Ctx.JsonAsync(HttpMethod.Put, kind == ProviderKind.GeminiCli ? "/api/providers/additional/geminiCli/path" : $"/api/providers/{provider}/path", new
        {
            path = executable,
        });

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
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
        var saved = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/qa/applications", new
        {
            name = "Page",
            startCommand = $"\"{app.Exe}\" --serve {port}",
            url = $"http://127.0.0.1:{port}/",
            approved = true,
        });

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/qa/run", new
        {
            applications = new[] { new { id = saved.GetProperty("id").GetString(), guest = true } },
            provider,
        });
        JsonElement run;
        do
        {
            await Task.Delay(500, TestContext.Current.CancellationToken);
            run = (await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/qa")).GetProperty("run");
        }
        while (run.GetProperty("status").GetString() == "running");

        output.WriteLine($"[{provider}] {run.GetRawText()}");
        Assert.Equal("completed", run.GetProperty("status").GetString());
        Assert.Equal(provider, run.GetProperty("provider").GetString());
        Assert.True(run.GetProperty("actions").GetInt32() > 2);
        Assert.Empty(await env.Repo.GitAsync("status", "--porcelain"));
    }
}
