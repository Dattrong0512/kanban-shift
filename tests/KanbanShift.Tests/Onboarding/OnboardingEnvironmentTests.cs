using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Onboarding;
using KanbanShift.Modules.Onboarding.Contracts;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Tests;

public sealed class OnboardingEnvironmentTests
{
    /// <summary>Only Windows has a limit on long paths.</summary>
    internal static string[] ExpectedIds => OperatingSystem.IsWindows()
        ? ["platform", "sqlite", "longpaths", "git", "claude", "codex", "gemini"]
        : ["platform", "sqlite", "git", "claude", "codex", "gemini"];

    private const string ExpectedLongPathsFix =
        @"Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\FileSystem' -Name LongPathsEnabled -Value 1";

    [Theory]
    [InlineData(ProviderKind.ClaudeCode, "Claude Code", "npm install -g @anthropic-ai/claude-code", "claude")]
    [InlineData(ProviderKind.Codex, "Codex", "npm install -g @openai/codex", "codex")]
    [InlineData(ProviderKind.GeminiCli, "Gemini CLI", "npm install -g @google/gemini-cli", "gemini")]
    public void Provider_metadata_and_check_ids_map_explicitly_for_each_provider(
        ProviderKind kind,
        string expectedDisplayName,
        string expectedInstallHint,
        string expectedCheckId)
    {
        Assert.Equal(expectedDisplayName, ProviderCatalog.DisplayName(kind));
        Assert.Equal(expectedInstallHint, ProviderCatalog.InstallHint(kind));
        Assert.Equal(expectedCheckId, EnvironmentChecker.ProviderCheckId(kind));
    }

    [Fact]
    public void Unknown_provider_kind_throws_argument_out_of_range()
    {
        const ProviderKind Unknown = (ProviderKind)999;

        Assert.Throws<ArgumentOutOfRangeException>(() => ProviderCatalog.DisplayName(Unknown));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProviderCatalog.InstallHint(Unknown));
        Assert.Throws<ArgumentOutOfRangeException>(() => EnvironmentChecker.ProviderCheckId(Unknown));
    }

    [Fact]
    public void Provider_catalog_all_keeps_only_profile_backed_providers()
    {
        Assert.Equal([ProviderKind.ClaudeCode, ProviderKind.Codex], ProviderCatalog.All);
    }

    [Fact]
    public void Providers_facade_builds_installations_using_catalog_metadata()
    {
        Assert.Equal(
            [
                (ProviderKind.ClaudeCode, "claude"),
                (ProviderKind.Codex, "codex"),
                (ProviderKind.GeminiCli, "gemini"),
            ],
            ProvidersFacade.Known);

        var installed = ProvidersFacade.BuildInstallation(
            ProviderKind.GeminiCli,
            "gemini",
            new ProbeResult(true, @"C:\tools\gemini.cmd", "gemini-cli 0.74.0", 0));

        Assert.Equal(ProviderKind.GeminiCli, installed.Kind);
        Assert.Equal("Gemini CLI", installed.DisplayName);
        Assert.Equal("gemini", installed.Command);
        Assert.True(installed.Installed);
        Assert.Equal("0.74.0", installed.Version);
        Assert.Equal("npm install -g @google/gemini-cli", installed.InstallHint);

        var missing = ProvidersFacade.BuildInstallation(
            ProviderKind.Codex,
            "codex",
            new ProbeResult(false, null, null, null));

        Assert.Equal(ProviderKind.Codex, missing.Kind);
        Assert.Equal("Codex", missing.DisplayName);
        Assert.Equal("codex", missing.Command);
        Assert.False(missing.Installed);
        Assert.Null(missing.Version);
        Assert.Equal("npm install -g @openai/codex", missing.InstallHint);
    }

    [Fact]
    public async Task Providers_facade_detect_returns_all_three_providers_with_catalog_hints()
    {
        var detected = await new ProvidersFacade().DetectAsync(TestContext.Current.CancellationToken);

        Assert.Equal([ProviderKind.ClaudeCode, ProviderKind.Codex, ProviderKind.GeminiCli], detected.Select(p => p.Kind).ToArray());
        foreach (var provider in detected)
        {
            Assert.Equal(ProviderCatalog.DisplayName(provider.Kind), provider.DisplayName);
            Assert.Equal(ProviderCatalog.InstallHint(provider.Kind), provider.InstallHint);
        }
    }

    [Fact]
    public void Build_provider_checks_handles_installed_and_missing_clis()
    {
        ProviderInstallation[] providers =
        [
            new(ProviderKind.ClaudeCode, "Claude Code", "claude", true, "2.1.346", ProviderCatalog.InstallHint(ProviderKind.ClaudeCode)),
            new(ProviderKind.Codex, "Codex", "codex", false, null, ProviderCatalog.InstallHint(ProviderKind.Codex)),
            new(ProviderKind.GeminiCli, "Gemini CLI", "gemini", false, null, ProviderCatalog.InstallHint(ProviderKind.GeminiCli)),
        ];

        var checks = EnvironmentChecker.BuildProviderChecks(providers);

        Assert.Equal(["claude", "codex", "gemini"], checks.Select(c => c.Id).ToArray());

        var claude = checks[0];
        Assert.Equal("Claude Code", claude.Label);
        Assert.Equal(CheckState.Ok, claude.State);
        Assert.Equal("Detected", claude.Summary);
        Assert.Equal("2.1.346", claude.Detail);
        Assert.Null(claude.Fix);

        var codex = checks[1];
        Assert.Equal("Codex", codex.Label);
        Assert.Equal(CheckState.Missing, codex.State);
        Assert.Equal("Not installed", codex.Summary);
        Assert.Null(codex.Detail);
        Assert.Equal("npm install -g @openai/codex", codex.Fix);

        var gemini = checks[2];
        Assert.Equal("Gemini CLI", gemini.Label);
        Assert.Equal(CheckState.Missing, gemini.State);
        Assert.Equal("Not installed", gemini.Summary);
        Assert.Null(gemini.Detail);
        Assert.Equal("npm install -g @google/gemini-cli", gemini.Fix);
    }

    [Fact]
    public void Build_git_check_tells_how_to_install_git_when_missing()
    {
        var ok = EnvironmentChecker.BuildGitCheck(new GitInstallation(true, "2.47.1.windows.1", @"C:\Program Files\Git\cmd\git.exe"));
        Assert.Equal("git", ok.Id);
        Assert.Equal("Git", ok.Label);
        Assert.Equal(CheckState.Ok, ok.State);
        Assert.Equal("Detected", ok.Summary);
        Assert.Equal("2.47.1.windows.1", ok.Detail);
        Assert.Null(ok.Fix);

        var missing = EnvironmentChecker.BuildGitCheck(new GitInstallation(false, null, null));
        Assert.Equal("git", missing.Id);
        Assert.Equal("Git", missing.Label);
        Assert.Equal(CheckState.Missing, missing.State);
        Assert.Equal("Not installed", missing.Summary);
        Assert.Null(missing.Detail);
        Assert.Equal(OperatingSystem.IsWindows() ? "winget install Git.Git" : "xcode-select --install", missing.Fix);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public void Build_long_paths_check_returns_exact_powershell_command_when_disabled(int? registryValue)
    {
        var check = EnvironmentChecker.BuildLongPathsCheck(registryValue);

        Assert.Equal("longpaths", check.Id);
        Assert.Equal("Long paths", check.Label);
        Assert.Equal(CheckState.Warning, check.State);
        Assert.Equal("Disabled", check.Summary);
        Assert.False(string.IsNullOrWhiteSpace(check.Detail));
        Assert.Equal(ExpectedLongPathsFix, check.Fix);
    }

    [Fact]
    public void Build_long_paths_check_reports_ok_without_fix_when_enabled()
    {
        var check = EnvironmentChecker.BuildLongPathsCheck(1);

        Assert.Equal("longpaths", check.Id);
        Assert.Equal("Long paths", check.Label);
        Assert.Equal(CheckState.Ok, check.State);
        Assert.Equal("Enabled", check.Summary);
        Assert.Null(check.Detail);
        Assert.Null(check.Fix);
    }

    [Fact]
    public async Task Check_async_returns_unique_expected_ids_and_valid_provider_states()
    {
        var checker = new EnvironmentChecker(new GitFacade(), new ProvidersFacade());
        var report = await checker.CheckAsync(TestContext.Current.CancellationToken);

        var ids = report.Checks.Select(c => c.Id).ToList();
        Assert.Equal(ExpectedIds, ids);
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());

        var providerKinds = new Dictionary<string, ProviderKind>(StringComparer.Ordinal)
        {
            ["claude"] = ProviderKind.ClaudeCode,
            ["codex"] = ProviderKind.Codex,
            ["gemini"] = ProviderKind.GeminiCli,
        };

        foreach (var (id, kind) in providerKinds)
        {
            var check = Assert.Single(report.Checks, c => c.Id == id);
            Assert.Equal(ProviderCatalog.DisplayName(kind), check.Label);
            if (check.State == CheckState.Ok)
            {
                Assert.Equal("Detected", check.Summary);
                Assert.Null(check.Fix);
            }
            else
            {
                Assert.Equal(CheckState.Missing, check.State);
                Assert.Equal("Not installed", check.Summary);
                Assert.Null(check.Detail);
                Assert.Equal(ProviderCatalog.InstallHint(kind), check.Fix);
            }
        }
    }
}
