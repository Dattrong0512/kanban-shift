using KanbanShift.Modules.Workflow.TestRuns;

namespace KanbanShift.Tests;

/// <summary>D34: options are only added where they reach the test runner for sure. Everything else runs as approved.</summary>
public sealed class TestCommandLineTests : IDisposable
{
    private readonly TempDir _dir = new();

    public TestCommandLineTests()
    {
        Write("playwright.config.ts", "export default {}");
        Write("e2e/pw.config.mjs", "export default {}");
        Write("package.json", """
            {"scripts": {
                "test": "vitest run",
                "e2e": "playwright test",
                "e2e:build": "npm run build && cross-env CI=1 playwright test --config e2e/pw.config.mjs",
                "e2e:cd": "cd e2e && playwright test",
                "e2e:two": "playwright test a && playwright test b",
                "e2e:pipe": "playwright test | tee log.txt",
                "e2e:ui": "playwright test --ui",
                "nested": "npm run e2e"
            }}
            """);
    }

    public void Dispose() => _dir.Dispose();

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_dir.Path, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private TestCommandInfo Inspect(string command, string folder = "") => TestCommandLine.Inspect(command, _dir.Path, Path.Combine(_dir.Path, folder));

    [Theory]
    [InlineData("npx playwright test", " ", "playwright.config.ts")]
    [InlineData("npx --no-install playwright test checkout --grep \"a & b\"", " ", "playwright.config.ts")]
    [InlineData("node_modules/.bin/playwright test --config=e2e/pw.config.mjs", " ", "e2e/pw.config.mjs")]
    [InlineData("npx playwright test -c playwright.config.ts --config e2e/pw.config.mjs", " ", "e2e/pw.config.mjs")]
    [InlineData("npm ci && npx playwright test", " ", "playwright.config.ts")]
    [InlineData("pnpm exec playwright test", " ", "playwright.config.ts")]
    [InlineData("yarn playwright test", " ", "playwright.config.ts")]
    [InlineData("npm run e2e", " -- ", "playwright.config.ts")]
    [InlineData("npm run e2e -- --grep pay", " ", "playwright.config.ts")]
    [InlineData("npm run e2e:build", " -- ", "e2e/pw.config.mjs")]
    [InlineData("pnpm e2e", " ", "playwright.config.ts")]
    [InlineData("yarn run e2e --grep pay", " ", "playwright.config.ts")]
    public void Playwright_commands_are_recognised_with_their_config(string command, string separator, string config)
    {
        var info = Inspect(command);
        Assert.Equal(TestRunner.Playwright, info.Runner);
        Assert.Equal((separator, Path.GetFullPath(Path.Combine(_dir.Path, config))), (info.Separator, info.ConfigFile));
        Assert.Equal(Path.GetDirectoryName(info.ConfigFile), info.ConfigDirectory);
    }

    [Theory(Skip = "Windows only", SkipUnless = nameof(TestOs.IsWindows), SkipType = typeof(TestOs))]
    [InlineData("node_modules\\.bin\\playwright.cmd test --config=e2e/pw.config.mjs")]
    public void A_windows_path_to_playwright_is_recognised(string command) =>
        Assert.Equal((TestRunner.Playwright, Path.Combine(_dir.Path, "e2e", "pw.config.mjs")), (Inspect(command).Runner, Inspect(command).ConfigFile));

    [Theory]
    [InlineData("npx playwright test | more")]
    [InlineData("npx playwright test > out.txt")]
    [InlineData("npx playwright test & echo done")]
    [InlineData("npx playwright test || exit 0")]
    [InlineData("cd e2e && npx playwright test")]
    [InlineData("npx playwright test a && npx playwright test b")]
    [InlineData("npx playwright test --ui")]
    [InlineData("npx playwright test --last-failed")]
    [InlineData("npx playwright test --only-changed=main")]
    [InlineData("npx playwright test --config ../other/pw.config.ts")]
    [InlineData("npx playwright test --config %CFG%")]
    [InlineData("npx playwright test --config missing.config.ts")]
    [InlineData("npm run e2e --silent-mode")]
    [InlineData("npm run e2e:cd")]
    [InlineData("npm run e2e:two")]
    [InlineData("npm run e2e:pipe")]
    [InlineData("npm run e2e:ui")]
    [InlineData("dotnet test --logger console")]
    [InlineData("dotnet test -- RunConfiguration.MaxCpuCount=1")]
    [InlineData("dotnet test a.csproj && dotnet test b.csproj")]
    public void Unclear_forms_run_as_approved_and_say_why(string command)
    {
        var info = Inspect(command);
        Assert.Equal(TestRunner.Other, info.Runner);
        Assert.False(string.IsNullOrEmpty(info.Note));
    }

    [Theory]
    [InlineData("npm test")]
    [InlineData("npm run nested")]
    [InlineData("npm run missing")]
    [InlineData("npm --prefix e2e run e2e")]
    [InlineData("npx eslint .")]
    [InlineData("echo ok")]
    [InlineData("go test ./...")]
    [InlineData("\"")]
    public void Other_commands_get_no_options_and_no_note(string command) => Assert.Equal(new TestCommandInfo(TestRunner.Other), Inspect(command));

    [Fact]
    public void Component_tests_and_a_project_without_a_config_are_handled()
    {
        Write("ct/playwright-ct.config.ts", "import { defineConfig } from '@playwright/experimental-ct-react'");
        Assert.Equal(TestRunner.Other, Inspect("npx playwright test -c ct/playwright-ct.config.ts").Runner);

        Directory.CreateDirectory(Path.Combine(_dir.Path, "plain"));
        var plain = Inspect("npx playwright test --reporter=line", "plain");
        Assert.Equal((TestRunner.Playwright, null, Path.Combine(_dir.Path, "plain"), "line"), (plain.Runner, plain.ConfigFile, plain.ConfigDirectory, plain.Reporter));
    }

    [Fact]
    public void Dotnet_test_gets_a_trx_logger_only_without_the_testing_platform()
    {
        Write("app/app.csproj", "<Project />");
        Assert.Equal(TestRunner.DotnetTest, Inspect("dotnet test app").Runner);
        Assert.Equal(TestRunner.DotnetTest, Inspect("dotnet build && dotnet test \"app/app.csproj\" -c Release").Runner);
        Assert.Equal(TestRunner.Other, Inspect("dotnet test --solution app.slnx").Runner);

        Write("app/app.csproj", "<Project><PropertyGroup><TestingPlatformDotnetTestSupport>true</TestingPlatformDotnetTestSupport></PropertyGroup></Project>");
        Assert.Contains("Microsoft.Testing.Platform", Inspect("dotnet test app").Note, StringComparison.Ordinal);

        Write("app/app.csproj", "<Project />");
        Write("global.json", """{"test": {"runner": "Microsoft.Testing.Platform"}}""");
        Assert.Equal(TestRunner.Other, Inspect("dotnet test app").Runner);
    }
}
