using System.Net;
using System.Text.Json;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Providers.Agents;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.IssueTrackingTests;

namespace KanbanShift.Tests;

/// <summary>D5: the shown sign-in matches what a session really uses on this computer.</summary>
public sealed class ClaudeSignInTests
{
    private const string Token = "gateway-token-0123456789";

    private static async Task<Ctx> StartAsync(TempDir profile)
    {
        var fakeJira = await FakeAtlassianMcp.StartAsync();
        var fixture = await HostFixture.StartAsync(s => s.AddSingleton(new ProviderOptions
        {
            PathVariableOverride = string.Empty,
            UserProfileOverride = profile.Path,
            SignInQuietPeriod = TimeSpan.Zero,
        }));
        var (cookie, csrf) = await fixture.LoginAsync();
        return new Ctx(fixture, fakeJira, cookie, csrf);
    }

    private static string InClaudeFolder(TempDir profile, string name) =>
        Path.Combine(Directory.CreateDirectory(Path.Combine(profile.Path, ".claude")).FullName, name);

    private static void WriteGateway(TempDir profile) =>
        File.WriteAllText(InClaudeFolder(profile, "settings.json"), $$"""
            {
              "hooks": { "PreToolUse": [] },
              "env": {
                "ANTHROPIC_AUTH_TOKEN": "{{Token}}",
                "ANTHROPIC_BASE_URL": "https://gateway.example.test",
                "ANTHROPIC_API_KEY": "sk-ant-never-passed-on",
                "CLAUDE_CODE_OAUTH_TOKEN": "never-passed-on",
                "NODE_OPTIONS": "--inspect"
              }
            }
            """);

    private static Task<JsonElement> UseAgentAsync(Ctx ctx, FakeAgent agent) =>
        ctx.JsonAsync(HttpMethod.Put, "/api/providers/claudeCode/path", new
        {
            path = agent.Exe,
        });

    private static async Task<string?> RefreshedStateAsync(Ctx ctx)
    {
        var status = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/refresh");
        return status.GetProperty("auth").GetProperty("state").GetString();
    }

    [Fact]
    public async Task A_token_in_the_users_claude_settings_is_used_by_sessions_and_never_shown()
    {
        using var profile = new TempDir();
        WriteGateway(profile);
        await using var ctx = await StartAsync(profile);
        using var agent = FakeAgent.Create(ProviderKind.ClaudeCode, new
        {
            loggedIn = true,
            authMethod = "oauth_token",
        });

        var status = await UseAgentAsync(ctx, agent);
        Assert.Equal("loggedIn", status.GetProperty("auth").GetProperty("state").GetString());
        Assert.Equal("settings", status.GetProperty("auth").GetProperty("method").GetString());
        Assert.Contains("gateway.example.test", status.GetProperty("auth").GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Token, status.GetRawText(), StringComparison.Ordinal);

        var registry = ctx.F.App.Services.GetRequiredService<IProviderRegistry>();
        var resolved = await registry.ResolveAsync(ProviderKind.ClaudeCode, null, TestContext.Current.CancellationToken);
        var env = ClaudeCodeAgent.BuildEnvironment(new AgentSessionSpec("s1", @"C:\ws", AgentMode.Ask, resolved, null, null, null, null, null, null));
        Assert.NotNull(env);
        Assert.Equal(["ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL"], env.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(Token, env["ANTHROPIC_AUTH_TOKEN"]);

        // The model list comes from the same endpoint.
        var modelProbe = agent.Log().Last(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "stream-json"));
        Assert.Contains("ANTHROPIC_BASE_URL", modelProbe["env"]!.AsArray().Select(e => e!.GetValue<string>()));

        // The test sends a real message. It is also how a token that the endpoint accepts again gets back into use.
        await registry.MarkAuthExpiredAsync(ProviderKind.ClaudeCode, "Invalid token", TestContext.Current.CancellationToken);
        Assert.NotEqual("loggedIn", await RefreshedStateAsync(ctx));
        var tested = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/test");
        Assert.True(tested.GetProperty("ok").GetBoolean(), tested.GetRawText());
        Assert.Equal("loggedIn", await RefreshedStateAsync(ctx));
    }

    [Fact]
    public async Task A_refused_settings_token_gives_way_to_the_account_sign_in()
    {
        using var profile = new TempDir();
        WriteGateway(profile);
        await using var ctx = await StartAsync(profile);
        using var agent = FakeAgent.Create(ProviderKind.ClaudeCode, new
        {
            refuseToken = true,
        });
        await UseAgentAsync(ctx, agent);

        // The CLI never ends the turn by itself. The second refusal does, and then the account answers.
        var tested = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/test");
        Assert.True(tested.GetProperty("ok").GetBoolean(), tested.GetRawText());

        var registry = ctx.F.App.Services.GetRequiredService<IProviderRegistry>();
        Assert.Null((await registry.ResolveAsync(ProviderKind.ClaudeCode, null, TestContext.Current.CancellationToken)).SignInEnvironment);
        Assert.Equal("claude.ai", (await registry.CheckAuthAsync(ProviderKind.ClaudeCode, TestContext.Current.CancellationToken)).Auth.Method);

        // A new token in the settings is tried again.
        File.WriteAllText(InClaudeFolder(profile, "settings.json"), """{ "env": { "ANTHROPIC_AUTH_TOKEN": "another-gateway-token-456" } }""");
        Assert.NotNull((await registry.ResolveAsync(ProviderKind.ClaudeCode, null, TestContext.Current.CancellationToken)).SignInEnvironment);
    }

    [Fact]
    public async Task A_refused_settings_token_without_an_account_asks_to_sign_in()
    {
        using var profile = new TempDir();
        WriteGateway(profile);
        await using var ctx = await StartAsync(profile);
        using var agent = FakeAgent.Create(ProviderKind.ClaudeCode, new
        {
            refuseToken = true,
            loggedIn = false,
        });
        await UseAgentAsync(ctx, agent);

        var tested = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/test");
        Assert.False(tested.GetProperty("ok").GetBoolean());
        Assert.True(tested.GetProperty("signInRefused").GetBoolean());
        Assert.Contains("gateway.example.test", tested.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal("expired", await RefreshedStateAsync(ctx));
    }

    [Theory]
    [InlineData("agent_error", 529L, 3L, "The provider is overloaded (529). Try 3 of 10 in 5 s.")]
    [InlineData("rate_limited", 429L, 1L, "The provider limits requests (429). Try 1 of 10 in 5 s.")]
    public void A_repeated_request_is_explained(string code, long status, long attempt, string expected) =>
        Assert.Equal(expected, ClaudeCodeAgent.RetryNotice(code, status, attempt, 10, 4600));

    [Fact]
    public async Task An_api_key_profile_does_not_get_the_token_from_the_settings()
    {
        using var profile = new TempDir();
        WriteGateway(profile);
        await using var ctx = await StartAsync(profile);
        using var agent = FakeAgent.Create(ProviderKind.ClaudeCode);
        await UseAgentAsync(ctx, agent);
        var created = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/profiles", new
        {
            name = "Work API",
            authMode = "apiKey",
            apiKey = "sk-ant-test-0123456789abcdef",
        });

        var registry = ctx.F.App.Services.GetRequiredService<IProviderRegistry>();
        var id = created.GetProperty("id").GetString();
        Assert.Null((await registry.ResolveAsync(ProviderKind.ClaudeCode, id, TestContext.Current.CancellationToken)).SignInEnvironment);
        await ctx.JsonAsync(HttpMethod.Delete, $"/api/provider-profiles/{id}", expected: HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_long_lived_token_signs_in_every_session_until_it_is_refused_or_removed()
    {
        const string LongLived = "sk-ant-oat01-abcdefghijklmnopqrstuvwxyz-0123456789_ABCDEF";
        using var profile = new TempDir();
        WriteGateway(profile);
        await using var ctx = await StartAsync(profile);
        using var agent = FakeAgent.Create(ProviderKind.ClaudeCode, new
        {
            loggedIn = false,
        });
        await UseAgentAsync(ctx, agent);
        var registry = ctx.F.App.Services.GetRequiredService<IProviderRegistry>();

        foreach (var wrong in new[] { "", "sk-ant-oat01-short", "sk-ant-api03-abcdefghijklmnopqrstuvwxyz0123456789" })
        {
            var refused = await ctx.JsonAsync(HttpMethod.Put, "/api/providers/claudeCode/long-lived", new { token = wrong }, HttpStatusCode.BadRequest);
            Assert.Equal("invalid_token", refused.GetProperty("code").GetString());
        }

        // A console breaks the token over two lines.
        var saved = await ctx.JsonAsync(HttpMethod.Put, "/api/providers/claudeCode/long-lived", new { token = LongLived.Insert(30, "\r\n") + " " });
        Assert.Equal("loggedIn", saved.GetProperty("auth").GetProperty("state").GetString());
        Assert.Equal("longLived", saved.GetProperty("auth").GetProperty("method").GetString());
        Assert.DoesNotContain(LongLived, saved.GetRawText(), StringComparison.Ordinal);

        // It was set up in the app, so it goes before the token in the Claude Code settings.
        var resolved = await registry.ResolveAsync(ProviderKind.ClaudeCode, null, TestContext.Current.CancellationToken);
        var env = ClaudeCodeAgent.BuildEnvironment(new AgentSessionSpec("s1", @"C:\ws", AgentMode.Ask, resolved, null, null, null, null, null, null));
        Assert.NotNull(env);
        Assert.Equal(LongLived, Assert.Single(env).Value);
        Assert.Equal("CLAUDE_CODE_OAUTH_TOKEN", env.Keys.Single());

        // A refused token stays refused. The app does not change to another sign-in on its own.
        await registry.MarkAuthExpiredAsync(ProviderKind.ClaudeCode, "Invalid token " + LongLived, TestContext.Current.CancellationToken);
        Assert.Equal("expired", await RefreshedStateAsync(ctx));
        var expired = await ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        Assert.DoesNotContain(LongLived, expired.GetRawText(), StringComparison.Ordinal);
        Assert.NotNull((await registry.ResolveAsync(ProviderKind.ClaudeCode, null, TestContext.Current.CancellationToken)).SignInEnvironment);

        ctx.F.Time.Advance(TimeSpan.FromMinutes(1));
        await ctx.JsonAsync(HttpMethod.Put, "/api/providers/claudeCode/long-lived", new { token = LongLived + "2" });
        Assert.Equal("loggedIn", await RefreshedStateAsync(ctx));

        var removed = await ctx.JsonAsync(HttpMethod.Delete, "/api/providers/claudeCode/long-lived");
        Assert.Equal("settings", removed.GetProperty("auth").GetProperty("method").GetString());
    }

    [Theory]
    [InlineData("oauth_token")]
    [InlineData("api_key_helper")]
    public async Task A_sign_in_that_sessions_cannot_use_is_not_shown_as_signed_in(string method)
    {
        using var profile = new TempDir();
        await using var ctx = await StartAsync(profile);
        using var agent = FakeAgent.Create(ProviderKind.ClaudeCode, new
        {
            loggedIn = true,
            authMethod = method,
        });

        var status = await UseAgentAsync(ctx, agent);
        Assert.Equal("loggedOut", status.GetProperty("auth").GetProperty("state").GetString());
        Assert.Contains("does not use", status.GetProperty("auth").GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_expired_sign_in_stays_expired_until_the_cli_signs_in_again()
    {
        using var profile = new TempDir();
        File.WriteAllText(InClaudeFolder(profile, ".credentials.json"), "{}");
        await using var ctx = await StartAsync(profile);
        using var agent = FakeAgent.Create(ProviderKind.ClaudeCode);
        var status = await UseAgentAsync(ctx, agent);
        Assert.Equal("loggedIn", status.GetProperty("auth").GetProperty("state").GetString());

        var registry = ctx.F.App.Services.GetRequiredService<IProviderRegistry>();
        await registry.MarkAuthExpiredAsync(ProviderKind.ClaudeCode, "OAuth session expired and could not be refreshed",
            TestContext.Current.CancellationToken);

        // The status command still says "signed in", but nothing changed since the provider refused this sign-in.
        Assert.Equal("expired", await RefreshedStateAsync(ctx));
        ctx.F.Time.Advance(ProviderService.RuntimeExpiryGuardWindow + TimeSpan.FromMinutes(1));
        Assert.Equal("expired", await RefreshedStateAsync(ctx));

        // Other settings do not hold a sign-in, so a change there means nothing.
        File.WriteAllText(InClaudeFolder(profile, "settings.json"), """{ "env": { "DISABLE_TELEMETRY": "1" } }""");
        Assert.Equal("expired", await RefreshedStateAsync(ctx));

        File.WriteAllText(InClaudeFolder(profile, ".credentials.json"), """{ "new": true }""");
        Assert.Equal("loggedIn", await RefreshedStateAsync(ctx));
    }
}
