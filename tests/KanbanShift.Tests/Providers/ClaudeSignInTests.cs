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

        // The endpoint can accept the token again without a change on this computer.
        await registry.MarkAuthExpiredAsync(ProviderKind.ClaudeCode, "Invalid token", TestContext.Current.CancellationToken);
        Assert.Equal("loggedIn", await RefreshedStateAsync(ctx));
    }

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
