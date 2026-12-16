using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.IssueTracking;
using KanbanShift.Modules.IssueTracking.Contracts;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Authentication;

namespace KanbanShift.Tests;

public class IssueTrackingTests
{
    [Theory]
    [InlineData("executeWrite")]
    [InlineData("executeDestructive")]
    [InlineData("addCommentToJiraIssue")]
    [InlineData("transitionJiraIssue")]
    public async Task Gateway_rejects_mutations_before_contacting_Atlassian(string tool)
    {
        await using var ctx = await SetupAsync();
        var gateway = ctx.F.App.Services.GetRequiredService<JiraGateway>();
        var auth = new JiraAuth("unconnected", JiraAuthKind.Oauth, null);
        var error = await Assert.ThrowsAsync<JiraException>(() =>
            gateway.CallAsync(auth, tool, new Dictionary<string, object?>(), CancellationToken.None));
        Assert.Equal("read_only", error.Code);
    }

    internal sealed record Ctx(HostFixture F, FakeAtlassianMcp Fake, string Cookie, string Csrf) : IAsyncDisposable
    {
        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null)
        {
            using var c = F.Client();
            var req = new HttpRequestMessage(method, path);
            if (body is not null)
            {
                req.Content = JsonContent.Create(body);
            }

            req.Headers.Add("Cookie", Cookie);
            req.Headers.Add("Origin", F.Origin);
            req.Headers.Add(LocalSecurityMiddleware.CsrfHeader, Csrf);
            return await c.SendAsync(req);
        }

        public async Task<JsonElement> JsonAsync(HttpMethod method, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var res = await SendAsync(method, path, body);
            var text = await res.Content.ReadAsStringAsync();
            Assert.True(res.StatusCode == expected, $"{method} {path}: expected {(int)expected}, got {(int)res.StatusCode}: {text}");
            return text.Length == 0 ? default : JsonElement.Parse(text);
        }

        public Task<JsonElement> ConnectAsync(string token = FakeAtlassianMcp.Token, HttpStatusCode expected = HttpStatusCode.OK) =>
            JsonAsync(HttpMethod.Post, "/api/jira/connection/api-token", new
            {
                email = FakeAtlassianMcp.Email,
                token,
            }, expected);

        public async ValueTask DisposeAsync()
        {
            await F.DisposeAsync();
            await Fake.DisposeAsync();
        }
    }

    internal static async Task<Ctx> SetupAsync()
    {
        var fake = await FakeAtlassianMcp.StartAsync();
        var f = await HostFixture.StartAsync(s => s.AddSingleton(new JiraOptions
        {
            Endpoint = fake.Endpoint,
            CallTimeout = TimeSpan.FromSeconds(20),
        }));
        var (cookie, csrf) = await f.LoginAsync();
        return new Ctx(f, fake, cookie, csrf);
    }

    [Fact]
    public async Task Api_token_connect_search_and_disconnect()
    {
        await using var ctx = await SetupAsync();
        var initial = await ctx.JsonAsync(HttpMethod.Get, "/api/jira/connection");
        Assert.Equal("disconnected", initial.GetProperty("status").GetString());

        var wrong = await ctx.ConnectAsync("wrong-token", HttpStatusCode.FailedDependency);
        Assert.Equal("reauth_required", wrong.GetProperty("code").GetString());
        Assert.DoesNotContain("wrong-token", wrong.GetRawText(), StringComparison.Ordinal);

        var connected = await ctx.ConnectAsync();
        Assert.Equal("connected", connected.GetProperty("status").GetString());
        Assert.Equal("apiToken", connected.GetProperty("authKind").GetString());
        Assert.Equal("cloud-1", connected.GetProperty("cloudId").GetString());
        Assert.Equal("https://acme.atlassian.net", connected.GetProperty("siteUrl").GetString());
        Assert.DoesNotContain(FakeAtlassianMcp.Token, connected.GetRawText(), StringComparison.Ordinal);

        // The token lives in Credential Manager, the database only has the reference.
        var tracker = ctx.F.App.Services.GetRequiredService<JiraConnectionService>();
        var connectionId = await ConnectionIdAsync(ctx);
        Assert.Equal(FakeAtlassianMcp.Token, ctx.F.Credentials.Read(JiraGateway.ApiTokenKind, connectionId));
        Assert.DoesNotContain(FakeAtlassianMcp.Token, await ScalarAsync(ctx,
            "SELECT group_concat(COALESCE(credential_ref, '') || COALESCE(account_email, '') || sites_json || COALESCE(status_detail, '')) FROM jira_connections"),
            StringComparison.Ordinal);

        for (var i = 1; i <= 3; i++)
        {
            ctx.Fake.AddIssue($"PROJ-{i}", $"Story {i}", "Body");
        }

        var page1 = await ctx.JsonAsync(HttpMethod.Post, "/api/jira/search", new
        {
            jql = "project = PROJ ORDER BY updated DESC",
            maxResults = 2,
        });
        Assert.Equal(2, page1.GetProperty("issues").GetArrayLength());
        Assert.False(page1.GetProperty("isLast").GetBoolean());
        var first = page1.GetProperty("issues")[0];
        Assert.Equal("PROJ-1", first.GetProperty("key").GetString());
        Assert.Equal("To Do", first.GetProperty("status").GetString());
        Assert.Equal("Story", first.GetProperty("issueType").GetString());

        var page2 = await ctx.JsonAsync(HttpMethod.Post, "/api/jira/search", new
        {
            jql = "project = PROJ ORDER BY updated DESC",
            maxResults = 2,
            nextPageToken = page1.GetProperty("nextPageToken").GetString(),
        });
        Assert.Single(page2.GetProperty("issues").EnumerateArray());
        Assert.True(page2.GetProperty("isLast").GetBoolean());
        var searchCall = ctx.Fake.Calls.Last(c => c.Tool == "searchJiraIssuesUsingJql");
        Assert.Equal("cloud-1", searchCall.Args.GetProperty("cloudId").GetString());

        var tested = await ctx.JsonAsync(HttpMethod.Post, "/api/jira/connection/test");
        Assert.Equal("connected", tested.GetProperty("status").GetString());
        Assert.True(tested.GetProperty("lastTestedAt").GetInt64() > 0);
        Assert.Equal(99, ctx.F.App.Services.GetRequiredService<JiraGateway>().RateLimit.Remaining);

        await ctx.JsonAsync(HttpMethod.Delete, "/api/jira/connection", expected: HttpStatusCode.NoContent);
        Assert.Null(ctx.F.Credentials.Read(JiraGateway.ApiTokenKind, connectionId));
        var after = await tracker.GetConnectionAsync();
        Assert.Equal(JiraConnectionStatus.Disconnected, after.Status);
        var notConnected = await ctx.JsonAsync(HttpMethod.Post, "/api/jira/search", new
        {
            jql = "project = PROJ",
        }, HttpStatusCode.Conflict);
        Assert.Equal("not_connected", notConnected.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Multiple_sites_require_a_choice_and_tool_errors_are_typed()
    {
        await using var ctx = await SetupAsync();
        ctx.Fake.Sites.Add(new
        {
            id = "cloud-2",
            name = "beta",
            url = "https://beta.atlassian.net/",
        });
        var connected = await ctx.ConnectAsync();
        Assert.Equal(2, connected.GetProperty("sites").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, connected.GetProperty("cloudId").ValueKind);

        var noSite = await ctx.JsonAsync(HttpMethod.Post, "/api/jira/search", new
        {
            jql = "project = PROJ",
        }, HttpStatusCode.Conflict);
        Assert.Equal("no_site", noSite.GetProperty("code").GetString());

        await ctx.JsonAsync(HttpMethod.Put, "/api/jira/connection/site", new
        {
            cloudId = "nope",
        }, HttpStatusCode.BadRequest);
        var chosen = await ctx.JsonAsync(HttpMethod.Put, "/api/jira/connection/site", new
        {
            cloudId = "cloud-2",
        });
        Assert.Equal("https://beta.atlassian.net", chosen.GetProperty("siteUrl").GetString());

        var tracker = ctx.F.App.Services.GetRequiredService<IIssueTracker>();
        var missing = await Assert.ThrowsAsync<JiraException>(() => tracker.GetIssueAsync("PROJ-404"));
        Assert.Equal("not_found", missing.Code);
        Assert.Equal(404, missing.StatusCode);

        ctx.Fake.AddIssue("PROJ-7", "Login", "## Acceptance Criteria\n- works");
        var issue = await tracker.GetIssueAsync("PROJ-7");
        Assert.Equal("Login", issue.GetProperty("fields").GetProperty("summary").GetString());
        var call = ctx.Fake.Calls.Last(c => c.Tool == "getJiraIssue");
        Assert.Equal("evidence", call.Args.GetProperty("view").GetString());
        Assert.Equal("cloud-2", call.Args.GetProperty("cloudId").GetString());
    }

    [Fact]
    public async Task Project_settings_validate_key_and_ac_source()
    {
        await using var ctx = await SetupAsync();
        using var repo = await GitTestRepo.CreateAsync();
        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
        {
            path = repo.Path,
        }, HttpStatusCode.Created);
        var id = project.GetProperty("id").GetString();

        var defaults = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{id}/jira");
        Assert.Equal(JsonValueKind.Null, defaults.GetProperty("jiraProjectKey").ValueKind);
        Assert.Equal("heading", defaults.GetProperty("acSource").GetProperty("kind").GetString());
        var headings = defaults.GetProperty("acSource").GetProperty("headings").EnumerateArray().Select(h => h.GetString()).ToList();
        Assert.Contains("Acceptance Criteria", headings);
        Assert.Contains("AC", headings);

        var badKey = await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{id}/jira", new
        {
            jiraProjectKey = "bad key!",
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_project_key", badKey.GetProperty("code").GetString());

        await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{id}/jira", new
        {
            jiraProjectKey = "PROJ",
            acSource = new
            {
                kind = "field",
            },
        }, HttpStatusCode.BadRequest);

        var saved = await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{id}/jira", new
        {
            jiraProjectKey = "proj",
            acSource = new
            {
                kind = "field",
                fieldId = "customfield_10042",
                fieldName = "Acceptance Criteria",
            },
        });
        Assert.Equal("PROJ", saved.GetProperty("jiraProjectKey").GetString());

        var again = await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{id}/jira", new
        {
            jiraProjectKey = "PROJ",
            acSource = new
            {
                kind = "none",
            },
        });
        Assert.Equal("none", again.GetProperty("acSource").GetProperty("kind").GetString());
        var read = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{id}/jira");
        Assert.Equal("none", read.GetProperty("acSource").GetProperty("kind").GetString());

        await ctx.JsonAsync(HttpMethod.Get, "/api/projects/01UNKNOWN/jira", expected: HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Loopback_authorization_returns_code_or_typed_error()
    {
        using (var ok = LoopbackAuthorization.Start())
        {
            Assert.Equal("127.0.0.1", ok.RedirectUri.Host);
            var context = new AuthorizationCallbackContext
            {
                AuthorizationUri = new Uri("https://auth.example.com/authorize?state=s1"),
                RedirectUri = ok.RedirectUri,
            };
            var opened = new List<Uri>();
            var result = await ok.WaitAsync(context, url =>
            {
                opened.Add(url);
                _ = Task.Run(async () =>
                {
                    using var http = new HttpClient();
                    using var _ = await http.GetAsync(new Uri(ok.RedirectUri + "/favicon.ico"));
                    using var __ = await http.GetAsync(new Uri(ok.RedirectUri + "?code=abc&state=s1&iss=https%3A%2F%2Fauth.example.com"));
                });
            }, TimeSpan.FromSeconds(10), CancellationToken.None);
            Assert.Equal("abc", result!.Code);
            Assert.Equal("s1", result.State);
            Assert.Single(opened);
        }

        using var denied = LoopbackAuthorization.Start();
        var ex = await Assert.ThrowsAsync<JiraException>(() => denied.WaitAsync(new AuthorizationCallbackContext
        {
            AuthorizationUri = new Uri("https://auth.example.com/authorize"),
            RedirectUri = denied.RedirectUri,
        }, _ =>
        {
            Task.Run(async () =>
            {
                using var http = new HttpClient();
                using var __ = await http.GetAsync(new Uri(denied.RedirectUri + "?error=access_denied&state=x"));
            });
        }, TimeSpan.FromSeconds(10), CancellationToken.None));
        Assert.Equal("authorization_denied", ex.Code);

        using var silent = LoopbackAuthorization.Start();
        var timeout = await Assert.ThrowsAsync<JiraException>(() => silent.WaitAsync(new AuthorizationCallbackContext
        {
            AuthorizationUri = new Uri("https://auth.example.com/authorize"),
            RedirectUri = silent.RedirectUri,
        }, _ => { }, TimeSpan.FromMilliseconds(300), CancellationToken.None));
        Assert.Equal("authorization_timeout", timeout.Code);
    }

    [Fact]
    public void Json_readers_tolerate_shapes_and_rate_limit_waits_for_reset()
    {
        var sites = JiraJson.ParseSites(JsonElement.Parse("""{"resources":[{"id":"c1","name":"a","url":"https://a.atlassian.net/"},{"id":"c1","url":"x"}]}"""));
        Assert.Single(sites);
        Assert.Equal("https://a.atlassian.net", sites[0].Url);

        var page = JiraJson.ParseSearchPage(JsonElement.Parse("""{"issues":[{"key":"A-1","fields":{"summary":"S","status":"Done"}},{"nokey":1}],"isLast":true}"""));
        Assert.Single(page.Issues);
        Assert.Equal("Done", page.Issues[0].Status);
        Assert.Null(page.Issues[0].Priority);
        Assert.True(page.IsLast);

        var time = new ManualTime(DateTimeOffset.UtcNow);
        var limit = new AtlassianRateLimit(time);
        using var exhausted = new HttpResponseMessage(HttpStatusCode.OK);
        exhausted.Headers.Add("X-Ratelimit-Remaining", "0");
        exhausted.Headers.Add("X-Ratelimit-Reset", time.GetUtcNow().AddSeconds(20).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        limit.Observe(exhausted);
        Assert.InRange(limit.DelayBeforeNext(), TimeSpan.FromSeconds(18), TimeSpan.FromSeconds(21));
        time.Advance(TimeSpan.FromSeconds(25));
        Assert.Equal(TimeSpan.Zero, limit.DelayBeforeNext());

        using var tooMany = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        tooMany.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
        limit.Observe(tooMany);
        Assert.Equal(TimeSpan.FromSeconds(7), limit.DelayBeforeNext());
    }

    private static Task<string> ConnectionIdAsync(Ctx ctx) => ScalarAsync(ctx, "SELECT id FROM jira_connections WHERE scope = 'global'");

    private static async Task<string> ScalarAsync(Ctx ctx, string sql)
    {
        var db = ctx.F.App.Services.GetRequiredService<KanbanShift.Infrastructure.Sqlite.SqliteDatabase>();
        await using var c = await db.OpenReadAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return (string)(await cmd.ExecuteScalarAsync())!;
    }
}
