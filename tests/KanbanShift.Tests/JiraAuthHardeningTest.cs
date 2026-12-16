using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.IssueTracking;
using KanbanShift.Modules.IssueTracking.Contracts;
using KanbanShift.Modules.Workflow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Authentication;

namespace KanbanShift.Tests;

public sealed class JiraAuthHardeningTest
{
    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Messages);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                messages.Enqueue(formatter(state, exception));
            }
        }
    }

    private static async Task<(IssueTrackingTests.Ctx Ctx, CapturingLoggerProvider Logs)> SetupWithLogsAsync()
    {
        var fake = await FakeAtlassianMcp.StartAsync();
        var logs = new CapturingLoggerProvider();
        var host = await HostFixture.StartAsync(s =>
        {
            s.AddSingleton(new JiraOptions
            {
                Endpoint = fake.Endpoint,
                CallTimeout = TimeSpan.FromSeconds(20),
            });
            s.AddLogging(b => b.AddProvider(logs));
        });
        var (cookie, csrf) = await host.LoginAsync();
        return (new IssueTrackingTests.Ctx(host, fake, cookie, csrf), logs);
    }

    private static async Task<JsonElement> ConnectOAuthAsync(IssueTrackingTests.Ctx ctx)
    {
        var startCount = CountOpenedUrls(ctx.F);
        await ctx.JsonAsync(HttpMethod.Post, "/api/jira/connection/oauth");
        var authorizeUrl = await WaitForNewOpenedUrlAsync(ctx.F, startCount);
        await ctx.Fake.CompleteAuthorizeCallbackAsync(new Uri(authorizeUrl));

        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var conn = await ctx.JsonAsync(HttpMethod.Get, "/api/jira/connection");
            var status = conn.GetProperty("status").GetString();
            if (status == "connected")
            {
                return conn;
            }

            if (status == "error")
            {
                Assert.Fail($"OAuth sign-in failed: {conn.GetRawText()}");
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("Timed out waiting for OAuth sign-in to complete.");
    }

    private static int CountOpenedUrls(HostFixture fixture)
    {
        lock (fixture.OpenedUrls)
        {
            return fixture.OpenedUrls.Count;
        }
    }

    private static async Task<string> WaitForNewOpenedUrlAsync(HostFixture fixture, int previousCount)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            lock (fixture.OpenedUrls)
            {
                if (fixture.OpenedUrls.Count > previousCount)
                {
                    return fixture.OpenedUrls[^1];
                }
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("Timed out waiting for the OAuth authorize URL to open.");
    }

    private static async Task<string> GlobalConnectionIdAsync(IssueTrackingTests.Ctx ctx)
    {
        var db = ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        await using var c = await db.OpenReadAsync();
        return await c.QuerySingleAsync<string>("SELECT id FROM jira_connections WHERE scope = 'global'");
    }

    private static async Task<string> DumpJiraDbTextAsync(IssueTrackingTests.Ctx ctx)
    {
        var db = ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        await using var c = await db.OpenReadAsync();
        var connections = await c.QuerySingleOrDefaultAsync<string>(
            "SELECT group_concat(COALESCE(credential_ref, '') || COALESCE(account_email, '') || sites_json || COALESCE(status_detail, '')) FROM jira_connections");
        var events = await c.QuerySingleOrDefaultAsync<string>(
            "SELECT group_concat(COALESCE(payload_json, '')) FROM events WHERE type = @type",
            new
            {
                type = IssueTrackingEvents.ConnectionChanged,
            });
        return (connections ?? "") + "\n" + (events ?? "");
    }

    private static void AssertSecretsNotLeaked(CapturingLoggerProvider logs, string extraText, params string?[] secrets)
    {
        var allLogs = string.Join("\n", logs.Messages);
        foreach (var secret in secrets)
        {
            if (string.IsNullOrEmpty(secret))
            {
                continue;
            }

            Assert.DoesNotContain(secret, allLogs, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, extraText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task OAuth_expired_access_token_refreshes_persists_and_retries_across_import_refresh_and_watcher()
    {
        var (ctx, logs) = await SetupWithLogsAsync();
        await using var _ = ctx;
        using var repo = await GitTestRepo.CreateAsync();

        var initialAccess = ctx.Fake.CurrentAccessToken;
        var initialRefresh = ctx.Fake.CurrentRefreshToken;

        var connected = await ConnectOAuthAsync(ctx);
        Assert.Equal("oauth", connected.GetProperty("authKind").GetString());
        Assert.Equal("cloud-1", connected.GetProperty("cloudId").GetString());

        var connectionId = await GlobalConnectionIdAsync(ctx);
        var redactor = ctx.F.App.Services.GetRequiredService<SecretRedactor>();
        var tokenCache = new CredentialTokenCache(ctx.F.Credentials, redactor, connectionId);
        var initialCached = tokenCache.TryRead();
        Assert.NotNull(initialCached);
        Assert.Equal(initialAccess, initialCached.AccessToken);
        Assert.Equal(initialRefresh, initialCached.RefreshToken);

        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
        {
            path = repo.Path,
        }, HttpStatusCode.Created);
        var projectId = project.GetProperty("id").GetString()!;

        // 1) Import: server returns 401 on expired access token -> refreshes once -> persists new tokens -> retries import once.
        ctx.Fake.AddIssue("PROJ-1", "Initial title", "## Acceptance Criteria\n- Works after refresh");
        ctx.Fake.ExpireCurrentAccessToken = true;
        ctx.Fake.ResetCounters();

        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = new[] { "PROJ-1" },
        });
        Assert.Equal("imported", imported[0].GetProperty("outcome").GetString());
        var ticketId = imported[0].GetProperty("ticketId").GetString()!;
        Assert.Equal(1, ctx.Fake.RefreshAttempts);
        Assert.Equal(1, ctx.Fake.UnauthorizedMcpResponses);

        var afterImport = tokenCache.TryRead();
        Assert.NotNull(afterImport);
        Assert.NotEqual(initialAccess, afterImport.AccessToken);
        Assert.NotEqual(initialRefresh, afterImport.RefreshToken);
        Assert.Equal(ctx.Fake.CurrentAccessToken, afterImport.AccessToken);
        Assert.Equal(ctx.Fake.CurrentRefreshToken, afterImport.RefreshToken);

        var afterImportAccess = afterImport.AccessToken;
        var afterImportRefresh = afterImport.RefreshToken;

        // 2) Refresh after cold restart (cached access token locally expired, McpClient rebuilt from Credential Manager).
        await ctx.F.App.Services.GetRequiredService<JiraGateway>().ResetAsync();
        await tokenCache.StoreTokensAsync(ctx.Fake.CreateTokenContainer(expired: true), CancellationToken.None);
        ctx.Fake.AddIssue("PROJ-1", "Updated title v2", "## Acceptance Criteria\n- Works after cold refresh");
        ctx.Fake.ResetCounters();

        var refreshed = await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/refresh");
        Assert.Equal("updated", refreshed.GetProperty("outcome").GetString());
        Assert.Equal(2, refreshed.GetProperty("version").GetInt32());
        Assert.Equal(1, ctx.Fake.RefreshAttempts);

        var afterRefresh = tokenCache.TryRead();
        Assert.NotNull(afterRefresh);
        Assert.NotEqual(afterImportAccess, afterRefresh.AccessToken);
        Assert.NotEqual(afterImportRefresh, afterRefresh.RefreshToken);
        Assert.Equal(ctx.Fake.CurrentAccessToken, afterRefresh.AccessToken);

        // 3) Ticket Watcher: access token expires before poll -> watcher refreshes without crashing and imports version 3.
        await ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{ticketId}/workflow/watch", new
        {
            mode = "notify",
            minutes = 5,
            dailyLimit = 3,
        });
        ctx.Fake.AddIssue("PROJ-1", "Updated title v3", "## Acceptance Criteria\n- Works in watcher");
        ctx.Fake.ExpireCurrentAccessToken = true;
        ctx.Fake.ResetCounters();

        var watcher = ctx.F.App.Services.GetRequiredService<TicketWatcher>();
        await watcher.CheckDueAsync(CancellationToken.None);

        Assert.Equal(1, ctx.Fake.RefreshAttempts);
        var detail = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}");
        Assert.Equal(3, detail.GetProperty("version").GetInt32());
        var watch = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}/workflow/watch");
        Assert.Equal("Requirements changed", watch.GetProperty("outcome").GetString());
        Assert.True(watch.GetProperty("lastCheck").GetInt64() > 0);

        var connAfter = await ctx.JsonAsync(HttpMethod.Get, "/api/jira/connection");
        Assert.Equal("connected", connAfter.GetProperty("status").GetString());

        var afterWatcher = tokenCache.TryRead();
        Assert.NotNull(afterWatcher);
        Assert.Equal(ctx.Fake.CurrentAccessToken, afterWatcher.AccessToken);

        var dbText = await DumpJiraDbTextAsync(ctx);
        AssertSecretsNotLeaked(logs, dbText + connAfter.GetRawText(),
            initialAccess, initialRefresh, afterImportAccess, afterImportRefresh, afterRefresh.AccessToken, afterWatcher.AccessToken, afterWatcher.RefreshToken!);
    }

    [Fact]
    public async Task OAuth_refresh_failure_transitions_to_reconnect_required_without_loops_or_token_leaks()
    {
        var (ctx, logs) = await SetupWithLogsAsync();
        await using var _ = ctx;
        using var repo = await GitTestRepo.CreateAsync();

        await ConnectOAuthAsync(ctx);
        var openedAfterSignIn = CountOpenedUrls(ctx.F);
        var accessToken = ctx.Fake.CurrentAccessToken;
        var refreshToken = ctx.Fake.CurrentRefreshToken;

        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
        {
            path = repo.Path,
        }, HttpStatusCode.Created);
        var projectId = project.GetProperty("id").GetString()!;
        ctx.Fake.AddIssue("PROJ-1", "Story", "## AC\n- one");
        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = new[] { "PROJ-1" },
        });
        var ticketId = imported[0].GetProperty("ticketId").GetString()!;

        await ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{ticketId}/workflow/watch", new
        {
            mode = "notify",
            minutes = 5,
            dailyLimit = 3,
        });

        // Access token expired AND refresh token revoked (400 invalid_grant).
        ctx.Fake.ExpireCurrentAccessToken = true;
        ctx.Fake.FailRefreshStatus = 400;
        ctx.Fake.FailRefreshError = "invalid_grant";
        ctx.Fake.ResetCounters();

        var failed = await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/refresh", expected: HttpStatusCode.FailedDependency);
        Assert.Equal("reauth_required", failed.GetProperty("code").GetString());
        Assert.Equal(1, ctx.Fake.RefreshAttempts);
        Assert.Equal(openedAfterSignIn, CountOpenedUrls(ctx.F));

        var conn = await ctx.JsonAsync(HttpMethod.Get, "/api/jira/connection");
        Assert.Equal("reconnectRequired", conn.GetProperty("status").GetString());
        Assert.Equal("oauth", conn.GetProperty("authKind").GetString());
        Assert.False(string.IsNullOrWhiteSpace(conn.GetProperty("error").GetString()));
        Assert.DoesNotContain("reauth_required:", conn.GetProperty("error").GetString()!, StringComparison.Ordinal);

        // Watcher tick and search fail fast without crashing, advancing watermark, or retrying revoked tokens.
        var mcpCountBefore = ctx.Fake.McpRequestCount;
        var watcher = ctx.F.App.Services.GetRequiredService<TicketWatcher>();
        await watcher.CheckDueAsync(CancellationToken.None);
        var watch = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}/workflow/watch");
        Assert.Equal("Reconnect required", watch.GetProperty("outcome").GetString());
        Assert.Equal(JsonValueKind.Null, watch.GetProperty("lastCheck").ValueKind);
        Assert.Equal(1, ctx.Fake.RefreshAttempts);
        Assert.Equal(mcpCountBefore, ctx.Fake.McpRequestCount);

        var blockedSearch = await ctx.JsonAsync(HttpMethod.Post, "/api/jira/search", new
        {
            jql = "project = PROJ",
        }, HttpStatusCode.FailedDependency);
        Assert.Equal("reauth_required", blockedSearch.GetProperty("code").GetString());
        Assert.Equal(1, ctx.Fake.RefreshAttempts);
        Assert.Equal(mcpCountBefore, ctx.Fake.McpRequestCount);

        // Explicit Test connection with 401 from token endpoint keeps reconnectRequired without looping.
        ctx.Fake.FailRefreshStatus = 401;
        var tested = await ctx.JsonAsync(HttpMethod.Post, "/api/jira/connection/test");
        Assert.Equal("reconnectRequired", tested.GetProperty("status").GetString());
        Assert.Equal(2, ctx.Fake.RefreshAttempts);

        // Reconnecting via OAuth clears ReconnectRequired on both connection and watcher status.
        ctx.Fake.FailRefreshStatus = null;
        ctx.Fake.ExpireCurrentAccessToken = false;
        var reconnected = await ConnectOAuthAsync(ctx);
        Assert.Equal("connected", reconnected.GetProperty("status").GetString());

        var clearedWatch = await WaitWatchOutcomeClearedAsync(ctx, ticketId);
        Assert.Equal(JsonValueKind.Null, clearedWatch.GetProperty("outcome").ValueKind);

        var dbText = await DumpJiraDbTextAsync(ctx);
        AssertSecretsNotLeaked(logs, dbText + failed.GetRawText() + conn.GetRawText() + tested.GetRawText(), accessToken, refreshToken);
    }

    private static async Task<JsonElement> WaitWatchOutcomeClearedAsync(IssueTrackingTests.Ctx ctx, string ticketId)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        JsonElement watch = default;
        while (DateTime.UtcNow < deadline)
        {
            watch = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}/workflow/watch");
            if (watch.GetProperty("outcome").ValueKind == JsonValueKind.Null)
            {
                return watch;
            }

            await Task.Delay(25);
        }

        return watch;
    }

    [Fact]
    public async Task OAuth_retry_still_401_stops_after_one_retry_and_marks_reconnect_required()
    {
        var (ctx, logs) = await SetupWithLogsAsync();
        await using var _ = ctx;

        await ConnectOAuthAsync(ctx);
        var oldAccess = ctx.Fake.CurrentAccessToken;
        var oldRefresh = ctx.Fake.CurrentRefreshToken;

        // Refresh succeeds, but server keeps returning 401 for every Bearer token -> single retry only.
        ctx.Fake.ExpireCurrentAccessToken = true;
        ctx.Fake.AlwaysRejectBearer = true;
        ctx.Fake.ResetCounters();

        var err = await ctx.JsonAsync(HttpMethod.Post, "/api/jira/search", new
        {
            jql = "project = PROJ",
        }, HttpStatusCode.FailedDependency);
        Assert.Equal("reauth_required", err.GetProperty("code").GetString());
        Assert.Equal(1, ctx.Fake.RefreshAttempts);
        Assert.Equal(2, ctx.Fake.McpRequestCount);

        var conn = await ctx.JsonAsync(HttpMethod.Get, "/api/jira/connection");
        Assert.Equal("reconnectRequired", conn.GetProperty("status").GetString());

        var dbText = await DumpJiraDbTextAsync(ctx);
        AssertSecretsNotLeaked(logs, dbText + err.GetRawText() + conn.GetRawText(),
            oldAccess, oldRefresh, ctx.Fake.CurrentAccessToken, ctx.Fake.CurrentRefreshToken);
    }

    [Fact]
    public async Task OAuth_transient_503_from_token_endpoint_does_not_mark_reconnect_required()
    {
        var (ctx, _) = await SetupWithLogsAsync();
        await using var _ = ctx;

        await ConnectOAuthAsync(ctx);
        ctx.Fake.ExpireCurrentAccessToken = true;
        ctx.Fake.FailRefreshStatus = 503;
        ctx.Fake.ResetCounters();

        var err = await ctx.JsonAsync(HttpMethod.Post, "/api/jira/search", new
        {
            jql = "project = PROJ",
        }, HttpStatusCode.BadGateway);
        Assert.Equal("jira_error", err.GetProperty("code").GetString());
        Assert.Equal(1, ctx.Fake.RefreshAttempts);

        var conn = await ctx.JsonAsync(HttpMethod.Get, "/api/jira/connection");
        Assert.Equal("connected", conn.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Basic_api_token_revoked_401_and_403_marks_reconnect_required_without_loops_or_leaks()
    {
        var (ctx, logs) = await SetupWithLogsAsync();
        await using var _ = ctx;
        using var repo = await GitTestRepo.CreateAsync();

        var firstToken = FakeAtlassianMcp.Token;
        var firstBasic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{FakeAtlassianMcp.Email}:{firstToken}"));
        await ctx.ConnectAsync(firstToken);

        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
        {
            path = repo.Path,
        }, HttpStatusCode.Created);
        var projectId = project.GetProperty("id").GetString()!;
        ctx.Fake.AddIssue("PROJ-1", "Story", "## AC\n- one");
        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = new[] { "PROJ-1" },
        });
        var ticketId = imported[0].GetProperty("ticketId").GetString()!;
        await ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{ticketId}/workflow/watch", new
        {
            mode = "notify",
            minutes = 5,
            dailyLimit = 3,
        });

        // Revoked API token returning 401 Unauthorized.
        ctx.Fake.RejectBasicAuth = true;
        ctx.Fake.BasicAuthFailureStatus = 401;
        ctx.Fake.ResetCounters();

        var failed401 = await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/refresh", expected: HttpStatusCode.FailedDependency);
        Assert.Equal("reauth_required", failed401.GetProperty("code").GetString());
        Assert.Equal(1, ctx.Fake.McpRequestCount);
        Assert.Equal(0, ctx.Fake.RefreshAttempts);

        var conn401 = await ctx.JsonAsync(HttpMethod.Get, "/api/jira/connection");
        Assert.Equal("reconnectRequired", conn401.GetProperty("status").GetString());
        Assert.Equal("apiToken", conn401.GetProperty("authKind").GetString());
        Assert.Contains("API token", conn401.GetProperty("error").GetString()!, StringComparison.Ordinal);

        // Watcher tick records Reconnect required without crashing or hammering Atlassian.
        var watcher = ctx.F.App.Services.GetRequiredService<TicketWatcher>();
        await watcher.CheckDueAsync(CancellationToken.None);
        var watch = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}/workflow/watch");
        Assert.Equal("Reconnect required", watch.GetProperty("outcome").GetString());
        Assert.Equal(1, ctx.Fake.McpRequestCount);

        // Reconnect with a new API token, then simulate 403 Forbidden revocation.
        var secondToken = "rotated-atlassian-api-token-999";
        var secondBasic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{FakeAtlassianMcp.Email}:{secondToken}"));
        ctx.Fake.ValidApiToken = secondToken;
        ctx.Fake.RejectBasicAuth = false;
        var reconnected = await ctx.ConnectAsync(secondToken);
        Assert.Equal("connected", reconnected.GetProperty("status").GetString());

        ctx.Fake.RejectBasicAuth = true;
        ctx.Fake.BasicAuthFailureStatus = 403;
        ctx.Fake.ResetCounters();

        var failed403 = await ctx.JsonAsync(HttpMethod.Post, "/api/jira/search", new
        {
            jql = "project = PROJ",
        }, HttpStatusCode.FailedDependency);
        Assert.Equal("reauth_required", failed403.GetProperty("code").GetString());
        Assert.Equal(1, ctx.Fake.McpRequestCount);

        var conn403 = await ctx.JsonAsync(HttpMethod.Get, "/api/jira/connection");
        Assert.Equal("reconnectRequired", conn403.GetProperty("status").GetString());
        Assert.Equal("apiToken", conn403.GetProperty("authKind").GetString());

        var dbText = await DumpJiraDbTextAsync(ctx);
        AssertSecretsNotLeaked(logs, dbText + failed401.GetRawText() + conn401.GetRawText() + failed403.GetRawText() + conn403.GetRawText(),
            firstToken, firstBasic, secondToken, secondBasic);
    }
}
