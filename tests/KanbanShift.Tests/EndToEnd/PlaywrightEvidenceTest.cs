using System.Diagnostics;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.TestRuns;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanShift.Tests;

/// <summary>
/// D34 with the real Playwright of frontend/node_modules: evidence is forced from outside, the project's own settings keep working and
/// the repository stays clean.
/// </summary>
public sealed class PlaywrightEvidenceTest
{
    private const string Config = """
        import { defineConfig } from '@playwright/test'
        export default defineConfig({
          testDir: './specs',
          globalSetup: './setup.ts',
          snapshotPathTemplate: 'snaps/{testFilePath}/{arg}{ext}',
          reporter: [['list'], ['./own-reporter.ts']],
          use: { video: 'off', screenshot: 'off', trace: 'off' },
          projects: [{ name: 'chromium', use: { video: 'off', viewport: { width: 640, height: 400 } } }],
        })
        """;

    private const string Spec = """
        import { expect, test } from '@playwright/test'
        test('passes @AC-01', async ({ page }) => {
          await page.setContent('<h1>Shop</h1>')
          await expect(page.locator('h1')).toHaveText('Shop')
        })
        test('fails', async ({ page }) => {
          await page.setContent('<h1>Shop</h1>')
          await expect(page.locator('h1')).toHaveText('Cart', { timeout: 300 })
        })
        test('flaky', async ({ page }, info) => {
          await page.setContent('<h1>Shop</h1>')
          expect(info.retry).toBe(1)
        })
        test('snapshot', () => {
          expect('hello').toMatchSnapshot('hi.txt')
        })
        """;

    [Fact]
    public async Task Real_run_keeps_the_projects_settings_and_records_evidence_for_every_test()
    {
        if (Environment.GetEnvironmentVariable("KANBANSHIFT_E2E") != "1")
        {
            Assert.Skip("Set KANBANSHIFT_E2E=1 after installing Playwright Chromium.");
        }

        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        await using var db = await TestDb.CreateAsync();
        using var home = new TempDir();
        InstallPlaywright(repo.Path);
        repo.Write(".gitignore", "node_modules/\n");
        repo.Write("package.json", """{"private": true, "scripts": {"e2e": "playwright test --config web/pw.config.ts"}}""");
        repo.Write("web/pw.config.ts", Config);
        repo.Write("web/setup.ts", "export default () => console.log('OWN-SETUP')\n");
        repo.Write("web/own-reporter.ts", "export default class { onEnd(r: { status: string }) { console.log('OWN-REPORTER ' + r.status) } }\n");
        repo.Write("web/snaps/shop.spec.ts/hi.txt", "hello");
        repo.Write("web/specs/shop.spec.ts", Spec);
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "tests");

        var paths = new EvidencePaths(home.AppPaths);
        var collector = new TestRunCollector(paths, db.Db, new SecretRedactor(), TimeProvider.System, NullLogger<TestRunCollector>.Instance);
        var run = new TestRunContext("result", "project", "ticket", 1, 1, repo.Path, null, "f", paths.ForRun("ticket", "result"), new ProjectWorkflowSettingsDto());
        var command = new VerificationCommandDto("c", "e2e", "npm run e2e", "", 600, true, "user", "approved");
        var prepared = await collector.PrepareAsync(run, command, 0, CancellationToken.None);
        var (exit, output) = await RunAsync(repo.Path, prepared.CommandLine);
        var collected = await collector.CollectAsync(run, command, prepared, output, CancellationToken.None);

        Assert.True(exit == 1, output);
        Assert.Contains("OWN-SETUP", output, StringComparison.Ordinal);
        Assert.Contains("OWN-REPORTER failed", output, StringComparison.Ordinal);
        Assert.Equal("", (await repo.GitAsync("status", "--porcelain")).Trim());
        Assert.False(collected.RunUnchanged);
        Assert.Equal(["Chromium"], collected.Summary!.Browsers);
        Assert.Equal([("fails", "failed"), ("flaky", "flaky"), ("passes @AC-01", "passed"), ("snapshot", "passed")],
            collected.Cases.Select(c => (c.Case.Title, c.Case.Status)));
        var failed = collected.Cases[0];
        Assert.Equal(("\"Cart\"", "\"Shop\"", "web/specs/shop.spec.ts", 8), (failed.Case.Expected, failed.Case.Actual, failed.Case.File, failed.Case.Line));

        // The project turned all three off. The passed test has them as well.
        foreach (var item in new[] { failed, collected.Cases[2] })
        {
            Assert.Superset(new HashSet<string> { "screenshot", "video", "trace" }, item.Evidence.Select(e => e.Kind).ToHashSet());
            Assert.All(item.Evidence, e => Assert.True(new FileInfo(Path.Combine(paths.Root, e.RelativePath)).Length > 0));
        }
    }

    /// <summary>A copy: the package of the web app has no "@playwright/test", which only forwards to "playwright/test".</summary>
    private static void InstallPlaywright(string repo)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "kanban-shift.slnx")))
        {
            root = root.Parent;
        }

        var source = Path.Combine(root!.FullName, "frontend", "node_modules");
        var modules = Path.Combine(repo, "node_modules");
        foreach (var package in new[] { "playwright", "playwright-core" })
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(source, package), "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(modules, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
        }

        var forward = Path.Combine(modules, "@playwright", "test");
        Directory.CreateDirectory(forward);
        File.WriteAllText(Path.Combine(forward, "package.json"), """{"name": "@playwright/test", "version": "0.0.0", "main": "index.js"}""");
        File.WriteAllText(Path.Combine(forward, "index.js"), "module.exports = require('playwright/test')\n");
        var script = TestOs.WriteScript(Directory.CreateDirectory(Path.Combine(modules, ".bin")).FullName, "playwright",
            "@node \"%~dp0..\\playwright\\cli.js\" %*\r\n", "exec node \"$(dirname \"$0\")/../playwright/cli.js\" \"$@\"\n");
        if (!OperatingSystem.IsWindows())
        {
            File.Move(script, Path.ChangeExtension(script, null));
        }
    }

    /// <summary>The same call as the Testing step.</summary>
    private static async Task<(int Exit, string Output)> RunAsync(string directory, string line)
    {
        var start = OperatingSystem.IsWindows() ? new ProcessStartInfo("cmd.exe", $"/d /s /c \"{line}\"") : new ProcessStartInfo(TestOs.Shell, TestOs.ShellArguments(line));
        start.WorkingDirectory = directory;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await output + await error);
    }
}
