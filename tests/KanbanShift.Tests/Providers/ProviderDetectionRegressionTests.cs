using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static KanbanShift.Tests.IssueTrackingTests;

namespace KanbanShift.Tests;

/// <summary>Regression tests for background provider detection: Refresh after a late install, and probe failures.</summary>
public sealed class ProviderDetectionRegressionTests
{
    [Fact]
    public async Task Default_host_does_not_launch_provider_probes_from_the_machine()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await HostFixture.StartAsync();
        var services = host.App.Services;
        var options = services.GetRequiredService<ProviderOptions>();
        Assert.Empty(options.PathVariableOverride!);
        Assert.Empty(options.UserProfileOverride!);

        var detector = services.GetServices<IHostedService>().OfType<ProviderStartupDetector>().Single();
        await detector.ExecuteTask!.WaitAsync(ct);
        var primary = await services.GetRequiredService<ProviderService>().ListAsync(ct);
        Assert.Equal(2, primary.Count);
        Assert.All(primary, cli => Assert.False(cli.Installed));
        var gemini = Assert.Single(await services.GetRequiredService<AdditionalCli>().ListAsync(ct));
        Assert.False(gemini.Installed);

        await using var db = await services.GetRequiredService<SqliteDatabase>().OpenReadAsync(ct);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM processes WHERE kind = 'probe'"));
    }

    private static async Task<Ctx> StartAsync(ProviderOptions options)
    {
        var fakeJira = await FakeAtlassianMcp.StartAsync();
        var fixture = await HostFixture.StartAsync(s => s.AddSingleton(options));
        var (cookie, csrf) = await fixture.LoginAsync();
        return new Ctx(fixture, fakeJira, cookie, csrf);
    }

    private static JsonElement Provider(JsonElement list, string kind) =>
        list.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == kind);

    private static void CopyInto(FakeAgent agent, string directory)
    {
        foreach (var file in Directory.GetFiles(agent.Dir))
        {
            File.Copy(file, Path.Combine(directory, Path.GetFileName(file)), overwrite: true);
        }
    }

    [Fact]
    public async Task Claude_uses_the_desktop_cli_and_resolves_it_again_after_an_update()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        using var profile = new TempDir();
        using var claude = FakeAgent.Create(ProviderKind.ClaudeCode, new { loggedIn = true, version = "2.1.99" });
        var desktop = Path.Combine(profile.Path, "Claude", "claude-code");
        var oldBuild = Directory.CreateDirectory(Path.Combine(desktop, "2.1.99", "old-build"));
        Directory.CreateDirectory(Path.Combine(desktop, "2.1.400", "incomplete"));
        CopyInto(claude, oldBuild.FullName);

        await using var host = await HostFixture.StartAsync(s => s.AddSingleton(new ProviderOptions
        {
            PathVariableOverride = string.Empty,
            UserProfileOverride = profile.Path,
            RoamingApplicationDataOverride = profile.Path,
        }));
        var providers = host.App.Services.GetRequiredService<ProviderService>();
        var initial = await providers.ResolveAsync(ProviderKind.ClaudeCode, null, ct);
        Assert.Equal(Path.Combine(oldBuild.FullName, "claude.exe"), initial.ExecutablePath, ignoreCase: true);

        claude.SetState(new { loggedIn = true, version = "2.1.358" });
        var newBuild = Directory.CreateDirectory(Path.Combine(desktop, "2.1.358", "new-build"));
        CopyInto(claude, newBuild.FullName);

        // Windows refuses to delete a program that is still mapped after its probe, but it can be renamed on the same volume.
        File.Move(initial.ExecutablePath, Path.Combine(profile.Path, "retired-claude.exe"));
        Assert.False(File.Exists(initial.ExecutablePath));

        var refreshed = await providers.ResolveAsync(ProviderKind.ClaudeCode, null, ct);
        Assert.Equal(Path.Combine(newBuild.FullName, "claude.exe"), refreshed.ExecutablePath, ignoreCase: true);
        Assert.Equal("2.1.358", (await providers.GetAsync(ProviderKind.ClaudeCode, ct)).Version);
    }

    [Fact]
    public async Task Refresh_detects_clis_installed_after_the_first_not_installed_probe()
    {
        using var pathDir = new TempDir();
        using var emptyProfile = new TempDir();
        await using var ctx = await StartAsync(new ProviderOptions
        {
            PathVariableOverride = pathDir.Path,
            UserProfileOverride = emptyProfile.Path,
        });

        // First load: nothing is on PATH yet, so both CLIs are detected as missing (without pressing Refresh).
        var before = await ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        foreach (var kind in new[] { "claudeCode", "codex" })
        {
            var dto = Provider(before, kind);
            Assert.False(dto.GetProperty("installed").GetBoolean());
            Assert.NotEqual(JsonValueKind.Null, dto.GetProperty("detectedAt").ValueKind);
        }

        // A second list must not re-probe and must not leave a finished probe behind.
        await ctx.JsonAsync(HttpMethod.Get, "/api/providers");

        // The user installs both CLIs, then presses Refresh on each card.
        using var claude = FakeAgent.Create(ProviderKind.ClaudeCode, new
        {
            loggedIn = true,
            version = "2.1.346",
        });
        using var codex = FakeAgent.Create(ProviderKind.Codex, new
        {
            loggedIn = true,
            sandbox = "ready",
        });
        CopyInto(claude, pathDir.Path);
        CopyInto(codex, pathDir.Path);

        // A folder notification without a sign-in change must not launch a probe after installation.
        var providers = ctx.F.App.Services.GetRequiredService<ProviderService>();
        await providers.RecheckSignInAsync(ProviderKind.Codex);
        Assert.Equal(0, VersionProbes(pathDir.Path));

        var claudeRefreshed = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/refresh");
        Assert.True(claudeRefreshed.GetProperty("installed").GetBoolean());
        Assert.Equal(Path.Combine(pathDir.Path, TestOs.Exe("claude")), claudeRefreshed.GetProperty("executablePath").GetString(), ignoreCase: true);
        Assert.Equal("loggedIn", claudeRefreshed.GetProperty("auth").GetProperty("state").GetString());

        var codexRefreshed = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/codex/refresh");
        Assert.True(codexRefreshed.GetProperty("installed").GetBoolean());
        Assert.Equal(Path.Combine(pathDir.Path, TestOs.Exe("codex")), codexRefreshed.GetProperty("executablePath").GetString(), ignoreCase: true);
        Assert.Equal("loggedIn", codexRefreshed.GetProperty("auth").GetProperty("state").GetString());

        // A second Refresh probes again instead of joining a finished probe: three --version runs in total.
        var claudeAgain = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/refresh");
        Assert.True(claudeAgain.GetProperty("installed").GetBoolean());
        Assert.Equal(3, VersionProbes(pathDir.Path));
    }

    /// <summary>Both fakes run from <paramref name="directory"/>, so they share one invocation log there.</summary>
    private static int VersionProbes(string directory)
    {
        var log = Path.Combine(directory, "fake-log.jsonl");
        if (!File.Exists(log))
        {
            return 0;
        }

        return File.ReadAllLines(log)
            .Where(line => line.Length > 0)
            .Select(line => System.Text.Json.Nodes.JsonNode.Parse(line)!["args"]!.AsArray().Select(a => a!.GetValue<string>()))
            .Count(args => args.SequenceEqual(["--version"]));
    }

    [Fact]
    public async Task Provider_list_reports_a_failed_probe_instead_of_failing_the_request()
    {
        using var pathDir = new TempDir();
        using var emptyProfile = new TempDir();
        using var codexHomeParent = new TempDir();
        using var codex = FakeAgent.Create(ProviderKind.Codex, new
        {
            loggedIn = true,
            sandbox = "ready",
        });
        CopyInto(codex, pathDir.Path);

        // A file where the isolated Codex home should be makes Directory.CreateDirectory throw during detection.
        var blockedCodexHome = Path.Combine(codexHomeParent.Path, "codex-home");
        await File.WriteAllTextAsync(blockedCodexHome, "not a directory", TestContext.Current.CancellationToken);

        await using var ctx = await StartAsync(new ProviderOptions
        {
            PathVariableOverride = pathDir.Path,
            UserProfileOverride = emptyProfile.Path,
            CodexHomeOverride = blockedCodexHome,
        });

        var list = await ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        var codexDto = Provider(list, "codex");
        Assert.True(codexDto.GetProperty("installed").GetBoolean());
        Assert.True(codexDto.GetProperty("detectedAt").GetInt64() > 0);
        Assert.Equal("unknown", codexDto.GetProperty("auth").GetProperty("state").GetString());
        Assert.StartsWith("Detection failed", codexDto.GetProperty("auth").GetProperty("detail").GetString(), StringComparison.Ordinal);

        var claudeDto = Provider(list, "claudeCode");
        Assert.False(claudeDto.GetProperty("installed").GetBoolean());

        // An explicit Refresh reports the same failure as data, not as a server error.
        var refreshed = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/codex/refresh", expected: HttpStatusCode.OK);
        Assert.StartsWith("Detection failed", refreshed.GetProperty("auth").GetProperty("detail").GetString(), StringComparison.Ordinal);
    }
}
