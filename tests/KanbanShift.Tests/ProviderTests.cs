using System.Net;
using System.Text.Json;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.IssueTrackingTests;

namespace KanbanShift.Tests;

/// <summary>M4a: detection, login state, models, profiles and login commands against the fake CLIs.</summary>
public sealed class ProviderTests
{
    [Fact]
    public void Additional_cli_flags_enable_only_verified_read_only_ask_capabilities()
    {
        var geminiWithoutMcp = AdditionalCli.Evaluate("gemini", "0.73.0", "--prompt --output-format stream-json --approval-mode plan (read-only)", true);
        Assert.True(geminiWithoutMcp.JsonEvents);
        Assert.True(geminiWithoutMcp.PlanMode);
        Assert.False(geminiWithoutMcp.ReadyForAsk);
        Assert.Contains("MCP", geminiWithoutMcp.BlockedReason, StringComparison.Ordinal);

        var geminiReady = AdditionalCli.Evaluate("gemini", "0.73.0",
            "--prompt --output-format stream-json --approval-mode plan --resume --allowed-mcp-server-names", true);
        Assert.True(geminiReady.ReadyForAsk);
        Assert.Null(geminiReady.BlockedReason);
        Assert.Equal(["ask"], geminiReady.AllowedModes);
        Assert.False(geminiReady.Capabilities.ApprovalRequests);
        Assert.Equal(AgentCapabilities.NoHostApproval, geminiReady.WriteBlockedReason);

        var openCodeNoPure = AdditionalCli.Evaluate("opencode", "1.19.6", "--format json --agent", true);
        Assert.True(openCodeNoPure.JsonEvents);
        Assert.False(openCodeNoPure.PlanMode);
        Assert.False(openCodeNoPure.ReadyForAsk);
        Assert.Contains("read-only", openCodeNoPure.BlockedReason, StringComparison.Ordinal);

        var openCodeReady = AdditionalCli.Evaluate("opencode", "1.19.6", "--format json --agent --pure --session", true);
        Assert.True(openCodeReady.ReadyForAsk);
        Assert.Null(openCodeReady.BlockedReason);
        Assert.Equal(["ask"], openCodeReady.AllowedModes);
        Assert.True(openCodeReady.Capabilities.Resume);
        Assert.False(openCodeReady.Capabilities.ApprovalRequests);
        Assert.Equal(AgentCapabilities.NoHostApproval, openCodeReady.WriteBlockedReason);

        Assert.False(AdditionalCli.Evaluate("gemini", null, "", false).Installed);
        Assert.False(AdditionalCli.Evaluate("opencode", "1.0.0", "--format text", true).JsonEvents);
    }

    [Fact]
    public async Task Additional_cli_endpoint_reports_both_tools_without_enabling_login()
    {
        var (ctx, _) = await SetupAsync();
        await using var owned = ctx;
        var list = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/check-additional");
        Assert.Equal("Gemini CLI", list[0].GetProperty("name").GetString());
        Assert.Equal("OpenCode", list[1].GetProperty("name").GetString());
        if (Environment.GetEnvironmentVariable("KANBANSHIFT_CLI_PROBE") == "1")
        {
            Assert.True(list[0].GetProperty("planMode").GetBoolean());
            Assert.All(list.EnumerateArray(), row =>
            {
                Assert.True(row.GetProperty("installed").GetBoolean());
                Assert.True(row.GetProperty("jsonEvents").GetBoolean());
                Assert.NotNull(row.GetProperty("version").GetString());
            });
        }

        await ctx.JsonAsync(HttpMethod.Post, "/api/providers/gemini/login", expected: HttpStatusCode.NotFound);
        await ctx.JsonAsync(HttpMethod.Post, "/api/providers/opencode/login", expected: HttpStatusCode.NotFound);
    }

    internal sealed class CapturingTerminal : ITerminalLauncher
    {
        public List<(string Title, string Exe, IReadOnlyList<string> Args, IReadOnlyDictionary<string, string>? Env)> Opened { get; } = [];

        public void Open(string title, string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment = null)
        {
            lock (Opened)
            {
                Opened.Add((title, executable, arguments, environment));
            }
        }
    }

    private static async Task<(Ctx Ctx, CapturingTerminal Terminal)> SetupAsync()
    {
        var terminal = new CapturingTerminal();
        var fake = await FakeAtlassianMcp.StartAsync();
        var f = await HostFixture.StartAsync(s => s.AddSingleton<ITerminalLauncher>(terminal));
        var (cookie, csrf) = await f.LoginAsync();
        return (new Ctx(f, fake, cookie, csrf), terminal);
    }

    private static Task<JsonElement> SetPathAsync(Ctx ctx, string kind, string path, HttpStatusCode expected = HttpStatusCode.OK) =>
        ctx.JsonAsync(HttpMethod.Put, $"/api/providers/{kind}/path", new
        {
            path,
        }, expected);

    [Fact]
    public async Task Claude_detection_reads_version_login_state_and_models_with_allowlisted_env()
    {
        var (ctx, _) = await SetupAsync();
        await using var _ctx = ctx;
        using var agent = FakeAgent.Create(ProviderKind.ClaudeCode, new
        {
            loggedIn = false,
            version = "2.0.1",
        });
        Environment.SetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN", "should-never-reach-the-child");

        var status = await SetPathAsync(ctx, "claudeCode", agent.Exe);
        Assert.True(status.GetProperty("installed").GetBoolean());
        Assert.True(status.GetProperty("pathOverridden").GetBoolean());
        Assert.Equal("2.0.1", status.GetProperty("version").GetString());
        Assert.False(status.GetProperty("versionVerified").GetBoolean());
        Assert.Equal("loggedOut", status.GetProperty("auth").GetProperty("state").GetString());
        var models = status.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("id").GetString()).ToList();
        Assert.Equal(["sonnet", "opus"], models);

        agent.SetState(new
        {
            loggedIn = true,
        });
        var refreshed = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/refresh");
        Assert.Equal("loggedIn", refreshed.GetProperty("auth").GetProperty("state").GetString());
        Assert.Equal("dev@example.com", refreshed.GetProperty("auth").GetProperty("account").GetString());
        Assert.Equal("pro", refreshed.GetProperty("auth").GetProperty("plan").GetString());
        Assert.True(refreshed.GetProperty("versionVerified").GetBoolean());

        var log = agent.Log();
        Assert.Contains(log, e => e["args"]!.AsArray().Select(a => a!.GetValue<string>()).SequenceEqual(["auth", "status"]));
        Assert.Contains(log, e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "stream-json"));
        Assert.All(log, e => Assert.DoesNotContain(e["env"]!.AsArray(), n => n!.GetValue<string>().StartsWith("ANTHROPIC_", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task Codex_runs_in_an_isolated_home_with_the_unelevated_sandbox()
    {
        var (ctx, _) = await SetupAsync();
        await using var _ctx = ctx;
        using var agent = FakeAgent.Create(ProviderKind.Codex, new
        {
            loggedIn = false,
            sandbox = "notConfigured",
        });

        var status = await SetPathAsync(ctx, "codex", agent.Exe);
        Assert.Equal("0.175.0", status.GetProperty("version").GetString());
        Assert.True(status.GetProperty("versionVerified").GetBoolean());
        Assert.Equal("loggedOut", status.GetProperty("auth").GetProperty("state").GetString());
        Assert.Equal("notConfigured", status.GetProperty("sandboxStatus").GetString());
        var def = status.GetProperty("models").EnumerateArray().Single(m => m.GetProperty("isDefault").GetBoolean());
        Assert.Equal("gpt-6.2-sol", def.GetProperty("id").GetString());

        var home = Path.Combine(ctx.F.App.Services.GetRequiredService<AppPaths>().Providers, "codex");
        var config = await File.ReadAllTextAsync(Path.Combine(home, "config.toml"));
        Assert.Contains("notify = []", config, StringComparison.Ordinal);
        Assert.Contains("sandbox = \"unelevated\"", config, StringComparison.Ordinal);
        var log = agent.Log();
        Assert.NotEmpty(log);
        Assert.All(log, e => Assert.Equal(home, e["codexHome"]!.GetValue<string>()));
        Assert.Contains(home, status.GetProperty("loginCommand").GetString(), StringComparison.Ordinal);

        agent.SetState(new
        {
            loggedIn = true,
        });
        var refreshed = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/codex/refresh");
        Assert.Equal("loggedIn", refreshed.GetProperty("auth").GetProperty("state").GetString());
        Assert.Equal("plus", refreshed.GetProperty("auth").GetProperty("plan").GetString());
        Assert.Equal("ready", refreshed.GetProperty("sandboxStatus").GetString());
    }

    [Fact]
    public async Task Path_override_must_be_an_existing_exe_and_login_opens_the_official_command()
    {
        var (ctx, terminal) = await SetupAsync();
        await using var _ctx = ctx;

        var notInstalled = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/codex/login", expected: HttpStatusCode.Conflict);
        Assert.Equal("not_installed", notInstalled.GetProperty("code").GetString());
        Assert.Empty(terminal.Opened);

        var bad = await SetPathAsync(ctx, "codex", Path.Combine(Path.GetTempPath(), "nope", "codex.exe"), HttpStatusCode.BadRequest);
        Assert.Equal("invalid_path", bad.GetProperty("code").GetString());
        await ctx.JsonAsync(HttpMethod.Post, "/api/providers/unknown/refresh", expected: HttpStatusCode.NotFound);

        using var codex = FakeAgent.Create(ProviderKind.Codex);
        using var claude = FakeAgent.Create(ProviderKind.ClaudeCode);
        await SetPathAsync(ctx, "codex", codex.Exe);
        await SetPathAsync(ctx, "claudeCode", claude.Exe);
        await ctx.JsonAsync(HttpMethod.Post, "/api/providers/codex/login");
        await ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/login");

        Assert.Equal(2, terminal.Opened.Count);
        var codexLogin = terminal.Opened[0];
        Assert.Equal(codex.Exe, codexLogin.Exe);
        Assert.Equal(["login"], codexLogin.Args);
        Assert.EndsWith(@"providers\codex", codexLogin.Env!["CODEX_HOME"], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["auth", "login"], terminal.Opened[1].Args);
        Assert.Null(terminal.Opened[1].Env);

        // Clearing the override falls back to discovery (PATH / well-known folders).
        var cleared = await SetPathAsync(ctx, "codex", "");
        Assert.False(cleared.GetProperty("pathOverridden").GetBoolean());
    }

    [Fact]
    public async Task Profiles_keep_api_keys_in_credential_manager_and_resolve_for_sessions()
    {
        var (ctx, _) = await SetupAsync();
        await using var _ctx = ctx;
        using var agent = FakeAgent.Create(ProviderKind.ClaudeCode);
        await SetPathAsync(ctx, "claudeCode", agent.Exe);
        const string Key = "sk-ant-test-0123456789abcdef";

        var list = await ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        var claude = list.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == "claudeCode");
        var subscription = claude.GetProperty("profiles").EnumerateArray().Single();
        Assert.Equal("Subscription", subscription.GetProperty("name").GetString());
        Assert.True(subscription.GetProperty("isDefault").GetBoolean());

        var noKey = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/profiles", new
        {
            name = "Work API",
            authMode = "apiKey",
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_key", noKey.GetProperty("code").GetString());
        var codexKey = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/codex/profiles", new
        {
            name = "Key",
            authMode = "apiKey",
            apiKey = Key,
        }, HttpStatusCode.BadRequest);
        Assert.Equal("unsupported", codexKey.GetProperty("code").GetString());

        var created = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/profiles", new
        {
            name = "Work API",
            authMode = "apiKey",
            apiKey = Key,
            defaultModel = "opus",
        });
        Assert.DoesNotContain(Key, created.GetRawText(), StringComparison.Ordinal);
        Assert.True(created.GetProperty("hasKey").GetBoolean());
        var id = created.GetProperty("id").GetString()!;
        var stored = ctx.F.Credentials.Read(ProviderService.ApiKeyKind, id);
        Assert.True(Key == stored, $"key not found for {id}; targets: {string.Join(", ", ctx.F.Credentials.ListTargets())}");

        await ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/profiles", new
        {
            name = "Work API",
        }, HttpStatusCode.Conflict);

        var registry = ctx.F.App.Services.GetRequiredService<IProviderRegistry>();
        var byDefault = await registry.ResolveAsync(ProviderKind.ClaudeCode, null, TestContext.Current.CancellationToken);
        Assert.Equal(ProfileAuthMode.Subscription, byDefault.AuthMode);
        Assert.Null(byDefault.ApiKey);
        Assert.Equal("sonnet", byDefault.Model);
        Assert.Equal(agent.Exe, byDefault.ExecutablePath);

        var updated = await ctx.JsonAsync(HttpMethod.Put, $"/api/provider-profiles/{id}", new
        {
            isDefault = true,
        });
        Assert.True(updated.GetProperty("isDefault").GetBoolean());
        var resolved = await registry.ResolveAsync(ProviderKind.ClaudeCode, null, TestContext.Current.CancellationToken);
        Assert.Equal(id, resolved.ProfileId);
        Assert.Equal(Key, resolved.ApiKey);
        Assert.Equal("opus", resolved.Model);

        var removeDefault = await ctx.JsonAsync(HttpMethod.Delete, $"/api/provider-profiles/{id}", expected: HttpStatusCode.Conflict);
        Assert.Equal("default_profile", removeDefault.GetProperty("code").GetString());
        await ctx.JsonAsync(HttpMethod.Put, $"/api/provider-profiles/{subscription.GetProperty("id").GetString()}", new
        {
            isDefault = true,
        });
        await ctx.JsonAsync(HttpMethod.Delete, $"/api/provider-profiles/{id}", expected: HttpStatusCode.NoContent);
        Assert.Null(ctx.F.Credentials.Read(ProviderService.ApiKeyKind, id));
        await ctx.JsonAsync(HttpMethod.Delete, $"/api/provider-profiles/{id}", expected: HttpStatusCode.NotFound);
        await Assert.ThrowsAsync<ProviderException>(() => registry.ResolveAsync(ProviderKind.ClaudeCode, id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Auth_expired_is_reported_until_the_next_refresh()
    {
        var (ctx, _) = await SetupAsync();
        await using var _ctx = ctx;
        using var agent = FakeAgent.Create(ProviderKind.ClaudeCode);
        await SetPathAsync(ctx, "claudeCode", agent.Exe);
        var registry = ctx.F.App.Services.GetRequiredService<IProviderRegistry>();

        await registry.MarkAuthExpiredAsync(ProviderKind.ClaudeCode, "OAuth token has expired", TestContext.Current.CancellationToken);
        var list = await ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        var claude = list.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == "claudeCode");
        Assert.Equal("expired", claude.GetProperty("auth").GetProperty("state").GetString());

        var refreshed = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/refresh");
        Assert.Equal("loggedIn", refreshed.GetProperty("auth").GetProperty("state").GetString());
    }
}
