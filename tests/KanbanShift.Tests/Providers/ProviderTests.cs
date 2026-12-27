using System.Net;
using System.Text.Json;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Providers.Agents;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.AspNetCore.SignalR.Client;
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

        Assert.False(AdditionalCli.Evaluate("gemini", null, "", false).Installed);
        Assert.False(AdditionalCli.Evaluate("gemini", "0.73.0", "--prompt", true).JsonEvents);
    }

    [Fact]
    public async Task Additional_cli_endpoint_reports_gemini_cli_without_enabling_login()
    {
        var (ctx, _) = await SetupAsync();
        await using var owned = ctx;
        var list = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/check-additional");
        Assert.Equal(1, list.GetArrayLength());
        Assert.Equal("Gemini CLI", list[0].GetProperty("name").GetString());
        Assert.False(list[0].GetProperty("installed").GetBoolean());
        await ctx.JsonAsync(HttpMethod.Post, "/api/providers/unknown/login", expected: HttpStatusCode.NotFound);
    }

    internal sealed class CapturingTerminal : ITerminalLauncher
    {
        public List<(string Title, string Exe, IReadOnlyList<string> Args, IReadOnlyDictionary<string, string>? Env)> Opened { get; } = [];

        private readonly List<TaskCompletionSource> _exits = [];

        public Task Open(string title, string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment = null,
            CancellationToken ct = default)
        {
            var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (ct.CanBeCanceled)
            {
                ct.Register(() => exit.TrySetCanceled(ct));
            }

            lock (Opened)
            {
                Opened.Add((title, executable, arguments, environment));
                _exits.Add(exit);
            }

            return exit.Task;
        }

        public void CompleteAllExits()
        {
            TaskCompletionSource[] pending;
            lock (Opened)
            {
                pending = [.. _exits];
            }

            foreach (var tcs in pending)
            {
                tcs.TrySetResult();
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
        Assert.Equal(["opus", "sonnet"], models);
        var displayNames = status.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("displayName").GetString()).ToList();
        Assert.Equal(["Claude Opus 5.6 (claude-opus-5-6)", "Claude Sonnet 5.6 (claude-sonnet-5-6)"], displayNames);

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
        Assert.Contains(log, e => e["args"]!.AsArray().Select(a => a!.GetValue<string>()).SequenceEqual(["--setting-sources", "", "auth", "status"]));
        Assert.Contains(log, e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "stream-json"));
        Assert.All(log, e => Assert.DoesNotContain(e["env"]!.AsArray(), n => n!.GetValue<string>().StartsWith("ANTHROPIC_", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task A_revoked_codex_sign_in_shows_as_expired_and_keeps_the_rest_of_the_status()
    {
        var (ctx, _) = await SetupAsync();
        await using var _ctx = ctx;
        using var agent = FakeAgent.Create(ProviderKind.Codex, new
        {
            accountError = "Your access token could not be refreshed because your refresh token was revoked. Please log out and sign in again.",
        });

        var status = await SetPathAsync(ctx, "codex", agent.Exe);

        Assert.Equal("expired", status.GetProperty("auth").GetProperty("state").GetString());
        Assert.Contains("Sign in here again", status.GetProperty("auth").GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal("ready", status.GetProperty("sandboxStatus").GetString());
        Assert.NotEmpty(status.GetProperty("models").EnumerateArray());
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
        // The sandbox is part of macOS.
        Assert.Equal(OperatingSystem.IsWindows() ? "notConfigured" : "ready", status.GetProperty("sandboxStatus").GetString());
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
        Assert.EndsWith(Path.Combine("providers", "codex"), codexLogin.Env!["CODEX_HOME"], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["auth", "login"], terminal.Opened[1].Args);
        Assert.Null(terminal.Opened[1].Env);

        await ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/long-lived/open");
        Assert.Equal(["setup-token"], terminal.Opened[2].Args);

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
    public async Task Auth_expired_is_preserved_across_background_probes_and_cleared_by_refresh_login_or_confirmed_turn()
    {
        var (ctx, terminal) = await SetupAsync();
        await using var _ctx = ctx;
        using var agent = FakeAgent.Create(ProviderKind.ClaudeCode);
        await SetPathAsync(ctx, "claudeCode", agent.Exe);
        var registry = ctx.F.App.Services.GetRequiredService<IProviderRegistry>();
        var service = ctx.F.App.Services.GetRequiredService<ProviderService>();
        var db = ctx.F.App.Services.GetRequiredService<KanbanShift.Infrastructure.Sqlite.SqliteDatabase>();

        var modelProbesBefore = agent.Log().Count(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "stream-json"));
        await registry.MarkAuthExpiredAsync(ProviderKind.ClaudeCode, "OAuth token has expired", TestContext.Current.CancellationToken);

        var list = await ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        var claude = list.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == "claudeCode");
        Assert.Equal("expired", claude.GetProperty("auth").GetProperty("state").GetString());

        // Background startup reprobe (allowClearExpired: false) must NOT overwrite runtime auth_state='expired'.
        await db.WriteAsync((c, tx) => Dapper.SqlMapper.ExecuteAsync(c,
            "UPDATE providers SET probe_schema_version = 0 WHERE kind = 'claudeCode'", transaction: tx), TestContext.Current.CancellationToken);
        await service.DetectOnStartupAsync(TestContext.Current.CancellationToken);

        var afterBackground = await ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        var claudeAfterBackground = afterBackground.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == "claudeCode");
        Assert.Equal("expired", claudeAfterBackground.GetProperty("auth").GetProperty("state").GetString());

        // Lightweight CheckAuthAsync does NOT spawn a heavy stream-json model discovery probe, keeps DB 'expired',
        // and reports the live CLI auth status to the caller.
        var modelProbesBeforeCheck = agent.Log().Count(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "stream-json"));
        var checkedAuth = await registry.CheckAuthAsync(ProviderKind.ClaudeCode, TestContext.Current.CancellationToken);
        var modelProbesAfterCheck = agent.Log().Count(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "stream-json"));
        Assert.Equal(modelProbesBeforeCheck, modelProbesAfterCheck);
        Assert.True(modelProbesBefore >= 1);
        Assert.Equal(AuthState.LoggedIn, checkedAuth.Auth.State);

        var stillExpired = await ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        var claudeStillExpired = stillExpired.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == "claudeCode");
        Assert.Equal("expired", claudeStillExpired.GetProperty("auth").GetProperty("state").GetString());

        // Explicit user Refresh verifies live CLI auth and clears 'expired' -> 'loggedIn' (e.g., after external re-login).
        var refreshed = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/refresh");
        Assert.Equal("loggedIn", refreshed.GetProperty("auth").GetProperty("state").GetString());

        // Completing a real login via RefreshAfterLoginExitAsync also clears 'expired' -> 'loggedIn'.
        await registry.MarkAuthExpiredAsync(ProviderKind.ClaudeCode, "OAuth token has expired", TestContext.Current.CancellationToken);
        await ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/login");
        terminal.CompleteAllExits();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        string? stateAfterLogin = null;
        while (DateTime.UtcNow < deadline)
        {
            var afterLogin = await ctx.JsonAsync(HttpMethod.Get, "/api/providers");
            stateAfterLogin = afterLogin.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == "claudeCode")
                .GetProperty("auth").GetProperty("state").GetString();
            if (stateAfterLogin == "loggedIn")
            {
                break;
            }

            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        Assert.Equal("loggedIn", stateAfterLogin);

        // A real successful turn (MarkAuthConfirmedAsync) also clears runtime 'expired' -> 'loggedIn'.
        await registry.MarkAuthExpiredAsync(ProviderKind.ClaudeCode, "OAuth session expired", TestContext.Current.CancellationToken);
        await registry.MarkAuthConfirmedAsync(ProviderKind.ClaudeCode, TestContext.Current.CancellationToken);
        var afterTurn = await ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        var claudeAfterTurn = afterTurn.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == "claudeCode");
        Assert.Equal("loggedIn", claudeAfterTurn.GetProperty("auth").GetProperty("state").GetString());
    }

    [Fact]
    public async Task AllowClearExpired_probe_never_joins_already_started_background_probe_and_clears_expired()
    {
        var (ctx, _) = await SetupAsync();
        await using var _ctx = ctx;
        using var agent = FakeAgent.Create(ProviderKind.ClaudeCode);
        await SetPathAsync(ctx, "claudeCode", agent.Exe);
        var service = ctx.F.App.Services.GetRequiredService<ProviderService>();
        var db = ctx.F.App.Services.GetRequiredService<KanbanShift.Infrastructure.Sqlite.SqliteDatabase>();

        await service.MarkAuthExpiredAsync(ProviderKind.ClaudeCode, "OAuth token has expired", TestContext.Current.CancellationToken);
        await db.WriteAsync((c, tx) => Dapper.SqlMapper.ExecuteAsync(c,
            "UPDATE providers SET probe_schema_version = 0 WHERE kind = 'claudeCode'", transaction: tx), TestContext.Current.CancellationToken);

        var firstProbeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeCount = 0;

        service.OnBeforeDetectForTest = async (kind, ct) =>
        {
            if (kind != ProviderKind.ClaudeCode)
            {
                return;
            }

            if (Interlocked.Increment(ref probeCount) == 1)
            {
                firstProbeStarted.TrySetResult();
                await releaseFirstProbe.Task.WaitAsync(ct).ConfigureAwait(false);
            }
        };

        try
        {
            var backgroundProbeTask = service.DetectOnStartupAsync(TestContext.Current.CancellationToken);
            await firstProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            // Launch an explicit refresh (allowClearExpired: true) while the background probe has ProbingStarted == true.
            var refreshTask = service.RefreshAsync(ProviderKind.ClaudeCode, TestContext.Current.CancellationToken);

            // Give RefreshAsync time to reach StartOrJoinProbeAsync and observe ProbingStarted == true.
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.False(refreshTask.IsCompleted);

            releaseFirstProbe.TrySetResult();
            await backgroundProbeTask.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            var refreshed = await refreshTask.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

            Assert.Equal(2, Volatile.Read(ref probeCount));
            Assert.Equal(AuthState.LoggedIn, refreshed.Auth.State);
        }
        finally
        {
            releaseFirstProbe.TrySetResult();
            service.OnBeforeDetectForTest = null;
        }
    }

    [Fact]
    public void Claude_stderr_strips_ansi_before_redacting_and_truncates_oversized_single_line()
    {
        var redactor = new SecretRedactor();
        redactor.RegisterScope("test", "sk-ant-secret-token-999");

        var sanitized = ClaudeCodeAgent.SanitizeStderrLine(
            "Error: \u001b[31msk-ant-\u001b[1msecret-token-999\u001b[0m failed",
            redactor);
        Assert.Contains("[REDACTED]", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-ant-secret-token-999", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token-999", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', sanitized);

        var giant = new string('E', ClaudeCodeAgent.MaxStderrChars + 5000);
        var truncated = ClaudeCodeAgent.TruncateStderrLine(giant);
        Assert.Equal(ClaudeCodeAgent.MaxStderrChars, truncated.Length);
        Assert.EndsWith("…", truncated, StringComparison.Ordinal);
    }

    [Fact]
    public void Claude_stderr_diagnostics_filter_noise_and_surface_actionable_auth_and_startup_errors()
    {
        Assert.Equal("Error: OAuth session expired", ClaudeCodeAgent.CleanStderrLine("\u001b[31mError: OAuth session expired\u001b[0m"));
        Assert.True(ClaudeCodeAgent.IsNoiseStderrLine("(node:1234) ExperimentalWarning: SQLite is experimental"));
        Assert.True(ClaudeCodeAgent.IsNoiseStderrLine("[DEBUG] reading settings"));
        Assert.True(ClaudeCodeAgent.IsActionableStderrLine("Error: OAuth session expired and could not be refreshed"));
        Assert.True(ClaudeCodeAgent.IsActionableStderrLine("Failed to connect to MCP server: ECONNREFUSED"));

        var formatted = ClaudeCodeAgent.FormatActionableStderr(
        [
            "(node:1234) ExperimentalWarning: fetch",
            "[DEBUG] verbose startup trace",
            "\u001b[31mError: OAuth session expired and could not be refreshed\u001b[0m",
            "Error: OAuth session expired and could not be refreshed",
            "Please log in again using claude auth login",
        ]);
        Assert.NotNull(formatted);
        Assert.DoesNotContain("ExperimentalWarning", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain("[DEBUG]", formatted, StringComparison.Ordinal);
        Assert.Contains("OAuth session expired and could not be refreshed", formatted, StringComparison.Ordinal);
        Assert.Contains("Please log in again", formatted, StringComparison.Ordinal);

        // When result text is empty and no keyword matches, fallback still surfaces non-noise lines.
        var fallback = ClaudeCodeAgent.FormatActionableStderr(["(node:1) DeprecationWarning: x", "Unexpected CLI startup termination"], includeFallback: true);
        Assert.Equal("Unexpected CLI startup termination", fallback);
    }

    [Fact]
    public void Terminal_launcher_uses_auto_closing_cmd_with_pause_on_failure()
    {
        var args = TerminalLauncher.BuildCommandArguments(
            "Codex login (KanbanShift)",
            @"C:\Program Files\Codex\codex.exe",
            ["login"],
            new Dictionary<string, string>
            {
                ["CODEX_HOME"] = @"C:\Users\dev\codex",
            });

        Assert.StartsWith("/c title Codex login (KanbanShift) && ", args, StringComparison.Ordinal);
        Assert.Contains("set \"CODEX_HOME=C:\\Users\\dev\\codex\" && ", args, StringComparison.Ordinal);
        Assert.Contains("\"C:\\Program Files\\Codex\\codex.exe\" login || pause", args, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Login_process_exit_automatically_reprobes_and_publishes_provider_changed()
    {
        var (ctx, terminal) = await SetupAsync();
        await using var _ctx = ctx;
        using var claude = FakeAgent.Create(ProviderKind.ClaudeCode, new
        {
            loggedIn = false,
        });
        using var codex = FakeAgent.Create(ProviderKind.Codex, new
        {
            loggedIn = false,
        });

        await SetPathAsync(ctx, "claudeCode", claude.Exe);
        await SetPathAsync(ctx, "codex", codex.Exe);

        await using var hub = new HubConnectionBuilder()
            .WithUrl(ctx.F.Origin + "/hubs/app", o =>
            {
                o.Headers["Cookie"] = ctx.Cookie;
                o.Headers["Origin"] = ctx.F.Origin;
            })
            .Build();
        var claudeChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var codexChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchingClaude = false;
        var watchingCodex = false;
        hub.On<JsonElement[]>("events", batch =>
        {
            foreach (var e in batch)
            {
                if (e.GetProperty("type").GetString() != ProviderEvents.Changed)
                {
                    continue;
                }

                var kind = e.GetProperty("payload").GetProperty("kind").GetString();
                if (Volatile.Read(ref watchingClaude) && kind == "claudeCode")
                {
                    claudeChanged.TrySetResult();
                }

                if (Volatile.Read(ref watchingCodex) && kind == "codex")
                {
                    codexChanged.TrySetResult();
                }
            }
        });
        await hub.StartAsync(TestContext.Current.CancellationToken);

        // Start Claude login, simulate successful login in the CLI, then exit the console without pressing Refresh.
        await ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/login");
        claude.SetState(new
        {
            loggedIn = true,
        });
        Volatile.Write(ref watchingClaude, true);
        terminal.CompleteAllExits();
        await claudeChanged.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        var afterClaude = await ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        var claudeDto = afterClaude.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == "claudeCode");
        Assert.Equal("loggedIn", claudeDto.GetProperty("auth").GetProperty("state").GetString());

        // Same for Codex login exit.
        await ctx.JsonAsync(HttpMethod.Post, "/api/providers/codex/login");
        codex.SetState(new
        {
            loggedIn = true,
        });
        Volatile.Write(ref watchingCodex, true);
        terminal.CompleteAllExits();
        await codexChanged.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        var afterCodex = await ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        var codexDto = afterCodex.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == "codex");
        Assert.Equal("loggedIn", codexDto.GetProperty("auth").GetProperty("state").GetString());
    }

    [Fact]
    public void Claude_and_codex_model_parsing_strips_default_pseudo_row_and_keeps_versioned_names_and_efforts()
    {
        var rawClaude = System.Text.Json.Nodes.JsonNode.Parse("""
            [
              {
                "value": "default",
                "displayName": "Default (recommended)",
                "description": "Opus 4.6 · Most capable for complex work",
                "supportsEffort": true,
                "supportedEffortLevels": ["low", "medium", "high", "max"]
              },
              {
                "value": "sonnet",
                "displayName": "Sonnet",
                "description": "Sonnet 4.6 · Best for everyday tasks",
                "supportsEffort": true,
                "supportedEffortLevels": ["low", "medium", "high"]
              },
              {
                "value": "haiku",
                "displayName": "Haiku",
                "description": "Haiku 4.5 · Fastest for quick answers",
                "supportsEffort": false,
                "supportedEffortLevels": []
              },
              {
                "value": "opus",
                "displayName": "Opus",
                "description": "Opus 4.6 · Most capable for complex work",
                "supportsEffort": true,
                "supportedEffortLevels": ["low", "medium", "high", "max"]
              }
            ]
            """) as System.Text.Json.Nodes.JsonArray;

        var claudeModels = ProviderModelCatalog.ParseClaudeModels(rawClaude);
        Assert.Equal(["opus", "sonnet", "haiku"], claudeModels.Select(m => m.Id));
        Assert.DoesNotContain(claudeModels, m => string.Equals(m.Id, "default", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(claudeModels, m => m.DisplayName.Contains("Default (recommended)", StringComparison.OrdinalIgnoreCase));

        var sonnet = claudeModels.Single(m => m.Id == "sonnet");
        Assert.Equal("Claude Sonnet 4.6 (claude-sonnet-4-6)", sonnet.DisplayName);
        Assert.False(sonnet.IsDefault);
        Assert.Equal(["low", "medium", "high"], sonnet.Efforts);

        var haiku = claudeModels.Single(m => m.Id == "haiku");
        Assert.Equal("Claude Haiku 4.5 (claude-haiku-4-5)", haiku.DisplayName);
        Assert.Empty(haiku.Efforts ?? []);

        var opus = claudeModels.Single(m => m.Id == "opus");
        Assert.Equal("Claude Opus 4.6 (claude-opus-4-6)", opus.DisplayName);
        Assert.True(opus.IsDefault);
        Assert.Equal(["low", "medium", "high", "max"], opus.Efforts);

        // Offline aliases follow the installed CLI. Do not guess a version or reasoning level.
        Assert.Empty(ProviderModelCatalog.ParseClaudeModels(null));
        var fallback = ProviderModelCatalog.ClaudeAliases();
        Assert.Equal(["opus", "sonnet", "fable", "haiku"], fallback.Select(m => m.Id));
        Assert.All(fallback, m => Assert.Empty(m.Efforts ?? []));
        Assert.All(fallback, m => Assert.Contains("latest", m.DisplayName, StringComparison.Ordinal));

        var generations = ProviderModelCatalog.Finish([
            new ModelDto("claude-sonnet-5-6", "Sonnet", true, ["medium"]),
            new ModelDto("claude-opus-4-6", "Older Opus", false, ["low"]),
            new ModelDto("claude-opus-5-6", "Opus", false, ["medium", "max"]),
        ]);
        Assert.Equal(["claude-sonnet-5-6", "claude-opus-5-6"], generations.Where(m => !m.Older).Select(m => m.Id));
        Assert.Equal(["medium", "max"], generations[1].Efforts);
        Assert.True(generations[2].Older);

        // Codex models carry full IDs in displayName and all reasoning effort levels.
        var rawCodex = (System.Text.Json.Nodes.JsonNode.Parse("""
            [
              {
                "id": "gpt-5.4",
                "displayName": "GPT-5.4",
                "description": "Flagship coding and reasoning model",
                "isDefault": true,
                "defaultReasoningEffort": "high",
                "supportedReasoningEfforts": [
                  { "reasoningEffort": "minimal" },
                  { "reasoningEffort": "low" },
                  { "reasoningEffort": "medium" },
                  { "reasoningEffort": "high" },
                  { "reasoningEffort": "xhigh" },
                  { "reasoningEffort": "max" },
                  { "reasoningEffort": "ultra" },
                  { "reasoningEffort": "persistent" }
                ]
              },
              {
                "id": "o3-mini",
                "displayName": "o3 Mini",
                "description": "Fast reasoning model",
                "isDefault": false,
                "supportedReasoningEfforts": ["low", "medium", "high"]
              }
            ]
            """) as System.Text.Json.Nodes.JsonArray)!.OfType<System.Text.Json.Nodes.JsonObject>();

        var codexModels = ProviderModelCatalog.ParseCodexModels(rawCodex);
        Assert.Equal(2, codexModels.Count);
        Assert.Equal("GPT-5.4 (gpt-5.4)", codexModels[0].DisplayName);
        Assert.Equal("Flagship coding and reasoning model", codexModels[0].Description);
        Assert.Equal(["minimal", "low", "medium", "high", "xhigh", "max", "ultra", "persistent"], codexModels[0].Efforts);
        Assert.Equal("high", codexModels[0].DefaultEffort);
        Assert.Equal("o3 Mini (o3-mini)", codexModels[1].DisplayName);
        Assert.Equal("Fast reasoning model", codexModels[1].Description);
        Assert.Equal(["low", "medium", "high"], codexModels[1].Efforts);
        Assert.Equal("Sonnet 4.6 · Best for everyday tasks", sonnet.Description);
    }

    [Fact]
    public async Task Gemini_models_are_discovered_and_custom_path_persists_in_app_settings()
    {
        var (ctx, _) = await SetupAsync();
        await using var owned = ctx;
        using var gemini = FakeAgent.Create(ProviderKind.GeminiCli);

        var updated = await ctx.JsonAsync(HttpMethod.Put, "/api/providers/additional/geminiCli/path", new
        {
            path = gemini.Exe,
        });
        Assert.True(updated.GetProperty("installed").GetBoolean());
        Assert.True(updated.GetProperty("pathOverridden").GetBoolean());
        var models = updated.GetProperty("models").EnumerateArray().ToList();
        Assert.Equal(2, models.Count);
        Assert.Equal("gemini-4-neon", models[0].GetProperty("id").GetString());
        Assert.Equal("Best for complex coding and reasoning", models[0].GetProperty("description").GetString());
        Assert.Equal(JsonValueKind.Null, updated.GetProperty("modelsUnavailableReason").ValueKind);

        // Verify persisted custom path in app_settings survives a fresh AdditionalCli instance (B25).
        var settings = ctx.F.App.Services.GetRequiredService<KanbanShift.Modules.Sessions.Contracts.IAppSettings>();
        var storedPath = await settings.GetValueAsync(AdditionalCli.GeminiPathSettingKey, TestContext.Current.CancellationToken);
        Assert.Equal(Path.GetFullPath(gemini.Exe), storedPath);

        using var restarted = new AdditionalCli(
            ctx.F.App.Services.GetRequiredService<ProcessLauncher>(),
            ctx.F.App.Services.GetRequiredService<KanbanShift.Infrastructure.Redaction.SecretRedactor>(),
            ctx.F.App.Services.GetRequiredService<KanbanShift.Infrastructure.Events.EventStore>(),
            TimeProvider.System,
            ctx.F.App.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(),
            ctx.F.App.Services.GetRequiredService<ProviderOptions>(),
            settings);
        var before = gemini.Log().Count;
        var loadedAfterRestart = await restarted.ListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(before, gemini.Log().Count);
        var geminiAfterRestart = Assert.Single(loadedAfterRestart);
        Assert.True(geminiAfterRestart.PathOverridden);
        Assert.Equal(Path.GetFullPath(gemini.Exe), geminiAfterRestart.ExecutablePath);
        Assert.Equal(2, geminiAfterRestart.Models!.Count);

        // A changed executable serves the previous result immediately and refreshes in the background.
        gemini.SetState(new { modelsJson = """[{"id":"gemini-updated"}]""" });
        File.SetLastWriteTimeUtc(gemini.Exe, File.GetLastWriteTimeUtc(gemini.Exe).AddMinutes(-5));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var stale = Assert.Single(await restarted.ListAsync(deadline.Token));
        Assert.Equal(2, stale.Models!.Count);
        var refreshedModels = stale.Models;
        while (refreshedModels is not { Count: > 0 } || refreshedModels[0].Id != "gemini-updated")
        {
            await Task.Delay(50, deadline.Token);
            refreshedModels = Assert.Single(await restarted.ListAsync(deadline.Token)).Models;
        }

        // Older Gemini CLI lacking `models list`: gracefully returns empty models + reason.
        gemini.SetState(new
        {
            modelsUnsupported = true,
        });
        var checkedOld = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/check-additional");
        var oldEntry = checkedOld[0];
        Assert.Empty(oldEntry.GetProperty("models").EnumerateArray());
        Assert.False(string.IsNullOrWhiteSpace(oldEntry.GetProperty("modelsUnavailableReason").GetString()));
    }

    [Fact]
    public async Task Stale_provider_cache_returns_immediately_and_reprobes_in_background()
    {
        var (ctx, _) = await SetupAsync();
        await using var owned = ctx;
        using var codex = FakeAgent.Create(ProviderKind.Codex);

        await SetPathAsync(ctx, "codex", codex.Exe);

        // Update FakeCodex to report a newer model with full effort levels and mark DB row schema stale.
        codex.SetState(new
        {
            modelsJson = """
                [
                  {
                    "id": "gpt-6.5-pro",
                    "displayName": "GPT-6.5 Pro",
                    "description": "Updated model after upgrade",
                    "isDefault": true,
                    "defaultReasoningEffort": "high",
                    "supportedReasoningEfforts": ["minimal", "low", "medium", "high", "xhigh", "max", "ultra", "persistent"]
                  }
                ]
                """,
        });

        var db = ctx.F.App.Services.GetRequiredService<KanbanShift.Infrastructure.Sqlite.SqliteDatabase>();
        await db.WriteAsync((c, tx) => Dapper.SqlMapper.ExecuteAsync(c,
            "UPDATE providers SET probe_schema_version = 0 WHERE kind = 'codex'", transaction: tx), TestContext.Current.CancellationToken);

        await using var hub = new HubConnectionBuilder()
            .WithUrl(ctx.F.Origin + "/hubs/app", o =>
            {
                o.Headers["Cookie"] = ctx.Cookie;
                o.Headers["Origin"] = ctx.F.Origin;
            })
            .Build();
        var codexChanges = System.Threading.Channels.Channel.CreateUnbounded<bool>();
        hub.On<JsonElement[]>("events", batch =>
        {
            foreach (var e in batch)
            {
                if (e.GetProperty("type").GetString() == ProviderEvents.Changed
                    && e.GetProperty("payload").GetProperty("kind").GetString() == "codex")
                {
                    codexChanges.Writer.TryWrite(true);
                }
            }
        });
        await hub.StartAsync(TestContext.Current.CancellationToken);

        // ListAsync returns cached data immediately while kicking off coalesced background re-probe.
        var immediate = await ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        var codexImmediate = immediate.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == "codex");
        Assert.NotEmpty(codexImmediate.GetProperty("models").EnumerateArray());

        // Drain any earlier ProviderChanged outbox event from SetPathAsync until the re-probe event updates models.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        JsonElement codexRefreshed = default;
        var updated = false;

        while (!updated)
        {
            await codexChanges.Reader.ReadAsync(deadline.Token);
            var refreshed = await ctx.JsonAsync(HttpMethod.Get, "/api/providers");
            codexRefreshed = refreshed.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == "codex");
            var models = codexRefreshed.GetProperty("models").EnumerateArray().ToArray();

            if (models.Length == 1 && models[0].GetProperty("id").GetString() == "gpt-6.5-pro")
            {
                updated = true;
            }
        }

        var model = Assert.Single(codexRefreshed.GetProperty("models").EnumerateArray());
        Assert.Equal("gpt-6.5-pro", model.GetProperty("id").GetString());
        Assert.Equal("Updated model after upgrade", model.GetProperty("description").GetString());
        Assert.Equal(
            ["minimal", "low", "medium", "high", "xhigh", "max", "ultra", "persistent"],
            model.GetProperty("efforts").EnumerateArray().Select(e => e.GetString()).ToArray());
    }
}
